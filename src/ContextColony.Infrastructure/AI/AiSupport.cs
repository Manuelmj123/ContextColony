using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ContextColony.Application.Abstractions;
using ContextColony.Application.AI;
using ContextColony.Domain.Entities;
using Npgsql;

namespace ContextColony.Infrastructure.AI;

/// <summary>Shared JSON options for AI settings and provider payloads (camelCase, string enums).</summary>
internal static class AiJson
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Rough token estimate used when a provider doesn't report usage (≈4 chars per token).</summary>
    public static int EstimateTokens(string? text) => string.IsNullOrEmpty(text) ? 0 : Math.Max(1, text.Length / 4);
}

/// <summary>Well-known names and HTTP client used by all remote providers.</summary>
public static class AiProviderNames
{
    public const string Builtin = "builtin";
    public const string Ollama = "ollama";
    public const string OpenAi = "openai";
    public const string AzureOpenAi = "azure-openai";
    public const string OpenAiCompatible = "openai-compatible";
    public const string Anthropic = "anthropic";
    public const string Gemini = "gemini";
    public const string None = "none";

    /// <summary>Named <see cref="IHttpClientFactory"/> client with the standard resilience pipeline (retries on 429/5xx, timeouts, circuit breaker).</summary>
    public const string HttpClient = "colony-ai";

    public const string BuiltinModel = "builtin-hash-v1";

    public static bool IsNone(string? provider) => string.IsNullOrWhiteSpace(provider) || provider.Equals(None, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Resolves provider API keys: stored credential (decrypted with Data Protection) or environment variable.</summary>
public sealed class AiCredentialResolver(NpgsqlDataSource dataSource, ISecretProtector protector)
{
    public async Task<string?> ResolveApiKeyAsync(AiProviderConfig config, CancellationToken ct)
    {
        if (config.CredentialId is { } id)
        {
            await using var cmd = dataSource.CreateCommand("SELECT encrypted_value FROM credentials WHERE id = @id");
            cmd.Parameters.AddWithValue("id", id);
            if (await cmd.ExecuteScalarAsync(ct) is string enc && enc.Length > 0)
                return protector.Unprotect(enc);
        }
        if (!string.IsNullOrWhiteSpace(config.ApiKeyEnvVar))
        {
            var v = Environment.GetEnvironmentVariable(config.ApiKeyEnvVar.Trim());
            if (!string.IsNullOrWhiteSpace(v)) return v;
        }
        return null;
    }
}

/// <summary>Base class for HTTP providers: JSON POST helper, error surfacing, "is this endpoint local?" detection.</summary>
public abstract class HttpAiProviderBase(IHttpClientFactory httpFactory, AiCredentialResolver credentials)
{
    protected AiCredentialResolver Credentials { get; } = credentials;

    protected async Task<JsonNode> PostJsonAsync(string url, object body, Action<HttpRequestHeaders>? headers, CancellationToken ct)
    {
        var client = httpFactory.CreateClient(AiProviderNames.HttpClient);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, AiJson.Options), Encoding.UTF8, "application/json"),
        };
        headers?.Invoke(req.Headers);
        using var resp = await client.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            var snippet = text.Length > 400 ? text[..400] : text;
            throw new HttpRequestException($"AI provider returned {(int)resp.StatusCode} {resp.StatusCode}: {snippet}", null, resp.StatusCode);
        }
        return JsonNode.Parse(text) ?? throw new InvalidOperationException("AI provider returned an empty response.");
    }

    protected async Task<string> RequireKeyAsync(AiProviderConfig config, string providerName, CancellationToken ct) =>
        await Credentials.ResolveApiKeyAsync(config, ct)
        ?? throw new InvalidOperationException($"No API key configured for provider '{providerName}' (set CredentialId or ApiKeyEnvVar).");

    protected static string TrimSlash(string url) => url.TrimEnd('/');

    /// <summary>
    /// An endpoint counts as local when it points at loopback, a private network, or a single-label host such as a
    /// docker-compose service name ("ollama"). Local providers may receive source code without the workspace opt-in.
    /// </summary>
    public static bool IsLocalEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return false;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase))
            return true;
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal;
            var b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }
        return !host.Contains('.'); // docker service name / intranet single-label host
    }
}

/// <summary>Workspace-level AI privacy setting lookup (raw SQL so AI services never touch a caller's DbContext).</summary>
internal static class WorkspaceSettingsReader
{
    public static async Task<WorkspaceSettings> GetAsync(NpgsqlDataSource ds, Guid? workspaceId, CancellationToken ct)
    {
        if (workspaceId is null || workspaceId == Guid.Empty) return new WorkspaceSettings();
        await using var cmd = ds.CreateCommand("SELECT settings::text FROM workspaces WHERE id = @id");
        cmd.Parameters.AddWithValue("id", workspaceId.Value);
        if (await cmd.ExecuteScalarAsync(ct) is string json)
        {
            try { return JsonSerializer.Deserialize<WorkspaceSettings>(json, AiJson.Options) ?? new WorkspaceSettings(); }
            catch (JsonException) { return new WorkspaceSettings(); }
        }
        return new WorkspaceSettings();
    }
}
