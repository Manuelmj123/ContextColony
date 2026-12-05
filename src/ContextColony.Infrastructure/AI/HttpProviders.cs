using System.Text.Json.Nodes;
using ContextColony.Application.AI;

namespace ContextColony.Infrastructure.AI;

// Provider adapters. Each one is a thin, dependency-free HTTP mapping of the vendor API onto
// IEmbeddingProvider / IChatProvider. Retries/timeouts come from the named HttpClient's standard
// resilience handler (see AiRegistration), caching/budget/privacy from EmbeddingService/ChatService.

/// <summary>Ollama (local models). Embeddings: POST /api/embed, chat: POST /api/chat.</summary>
public sealed class OllamaProvider(IHttpClientFactory http, AiCredentialResolver creds) : HttpAiProviderBase(http, creds), IEmbeddingProvider, IChatProvider
{
    public const string DefaultEndpoint = "http://ollama:11434";
    public string Name => AiProviderNames.Ollama;
    public bool IsLocal(AiProviderConfig config) => IsLocalEndpoint(config.Endpoint ?? DefaultEndpoint);
    private static string Base(AiProviderConfig c) => TrimSlash(string.IsNullOrWhiteSpace(c.Endpoint) ? DefaultEndpoint : c.Endpoint);

    public async Task<(IReadOnlyList<float[]> Vectors, int InputTokens)> EmbedAsync(AiProviderConfig config, IReadOnlyList<string> texts, CancellationToken ct)
    {
        var model = string.IsNullOrWhiteSpace(config.Model) ? "nomic-embed-text" : config.Model;
        var json = await PostJsonAsync($"{Base(config)}/api/embed", new { model, input = texts, truncate = true }, null, ct);
        var vectors = (json["embeddings"] as JsonArray ?? []).Select(ToVector).ToList();
        if (vectors.Count != texts.Count) throw new InvalidOperationException($"Ollama returned {vectors.Count} embeddings for {texts.Count} inputs.");
        return (vectors, json["prompt_eval_count"]?.GetValue<int>() ?? 0);
    }

    public async Task<ChatResult> CompleteAsync(AiProviderConfig config, ChatRequest request, CancellationToken ct)
    {
        var model = string.IsNullOrWhiteSpace(config.Model) ? "llama3.1" : config.Model;
        var body = new
        {
            model, stream = false,
            messages = new object[] { new { role = "system", content = request.System }, new { role = "user", content = request.Prompt } },
            options = new { temperature = request.Temperature, num_predict = request.MaxTokens },
        };
        var json = await PostJsonAsync($"{Base(config)}/api/chat", body, null, ct);
        var text = json["message"]?["content"]?.GetValue<string>() ?? "";
        return new ChatResult(text, Name, model, json["prompt_eval_count"]?.GetValue<int>() ?? 0, json["eval_count"]?.GetValue<int>() ?? 0);
    }

    internal static float[] ToVector(JsonNode? node) => (node as JsonArray ?? []).Select(v => v!.GetValue<float>()).ToArray();
}

/// <summary>
/// OpenAI, Azure OpenAI and any OpenAI-compatible server (LM Studio, vLLM, llama.cpp server, LocalAI…).
/// The three differ only in URL shape and auth header, so one class serves all of them.
/// </summary>
public sealed class OpenAiFamilyProvider : HttpAiProviderBase, IEmbeddingProvider, IChatProvider
{
    private readonly string _name;
    public OpenAiFamilyProvider(string name, IHttpClientFactory http, AiCredentialResolver creds) : base(http, creds) => _name = name;
    public string Name => _name;

    public bool IsLocal(AiProviderConfig config) => _name == AiProviderNames.OpenAiCompatible && IsLocalEndpoint(config.Endpoint);

    private string Url(AiProviderConfig c, string operation, string model) => _name switch
    {
        AiProviderNames.AzureOpenAi => $"{TrimSlash(c.Endpoint ?? throw new InvalidOperationException("Azure OpenAI requires an Endpoint (https://<resource>.openai.azure.com)."))}/openai/deployments/{Uri.EscapeDataString(model)}/{operation}?api-version={Uri.EscapeDataString(c.ApiVersion ?? "2024-10-21")}",
        AiProviderNames.OpenAiCompatible => $"{TrimSlash(c.Endpoint ?? throw new InvalidOperationException("openai-compatible requires an Endpoint, e.g. http://localhost:1234/v1."))}/{operation}",
        _ => $"{TrimSlash(string.IsNullOrWhiteSpace(c.Endpoint) ? "https://api.openai.com/v1" : c.Endpoint)}/{operation}",
    };

    private async Task<Action<System.Net.Http.Headers.HttpRequestHeaders>> AuthAsync(AiProviderConfig c, CancellationToken ct)
    {
        if (_name == AiProviderNames.AzureOpenAi)
        {
            var key = await RequireKeyAsync(c, _name, ct);
            return h => h.Add("api-key", key);
        }
        // openai-compatible local servers frequently need no key at all
        var k = _name == AiProviderNames.OpenAiCompatible ? await Credentials.ResolveApiKeyAsync(c, ct) : await RequireKeyAsync(c, _name, ct);
        return h => { if (!string.IsNullOrEmpty(k)) h.Authorization = new("Bearer", k); };
    }

    public async Task<(IReadOnlyList<float[]> Vectors, int InputTokens)> EmbedAsync(AiProviderConfig config, IReadOnlyList<string> texts, CancellationToken ct)
    {
        var model = string.IsNullOrWhiteSpace(config.Model) ? "text-embedding-3-small" : config.Model;
        var body = new Dictionary<string, object?> { ["input"] = texts, ["model"] = model };
        if (config.Dimensions is > 0 && _name != AiProviderNames.OpenAiCompatible) body["dimensions"] = config.Dimensions;
        var json = await PostJsonAsync(Url(config, "embeddings", model), body, await AuthAsync(config, ct), ct);
        var data = (json["data"] as JsonArray ?? []).OrderBy(d => d?["index"]?.GetValue<int>() ?? 0).Select(d => OllamaProvider.ToVector(d?["embedding"])).ToList();
        if (data.Count != texts.Count) throw new InvalidOperationException($"{_name} returned {data.Count} embeddings for {texts.Count} inputs.");
        return (data, json["usage"]?["prompt_tokens"]?.GetValue<int>() ?? 0);
    }

    public async Task<ChatResult> CompleteAsync(AiProviderConfig config, ChatRequest request, CancellationToken ct)
    {
        var model = string.IsNullOrWhiteSpace(config.Model) ? "gpt-4o-mini" : config.Model;
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new object[] { new { role = "system", content = request.System }, new { role = "user", content = request.Prompt } },
        };
        // Official OpenAI reasoning models reject max_tokens/temperature; compatible servers expect max_tokens.
        if (_name == AiProviderNames.OpenAi) body["max_completion_tokens"] = request.MaxTokens;
        else { body["max_tokens"] = request.MaxTokens; body["temperature"] = request.Temperature; }
        var json = await PostJsonAsync(Url(config, "chat/completions", model), body, await AuthAsync(config, ct), ct);
        var text = json["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "";
        return new ChatResult(text, _name, model, json["usage"]?["prompt_tokens"]?.GetValue<int>() ?? 0, json["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0);
    }
}

/// <summary>
/// Anthropic Messages API (chat only — Anthropic has no embeddings endpoint). Current models reject
/// non-default sampling parameters, so temperature is not sent; only "text" content blocks are read
/// (adaptive-thinking blocks are skipped) and a "refusal" stop reason is surfaced as an error so callers fall back.
/// </summary>
public sealed class AnthropicProvider(IHttpClientFactory http, AiCredentialResolver creds) : HttpAiProviderBase(http, creds), IChatProvider
{
    public const string DefaultModel = "claude-haiku-5-5";
    public string Name => AiProviderNames.Anthropic;
    public bool IsLocal(AiProviderConfig config) => false;

    public async Task<ChatResult> CompleteAsync(AiProviderConfig config, ChatRequest request, CancellationToken ct)
    {
        var key = await RequireKeyAsync(config, Name, ct);
        var model = string.IsNullOrWhiteSpace(config.Model) ? DefaultModel : config.Model;
        var url = $"{TrimSlash(string.IsNullOrWhiteSpace(config.Endpoint) ? "https://api.anthropic.com" : config.Endpoint)}/v1/messages";
        var body = new
        {
            model,
            max_tokens = Math.Max(request.MaxTokens, 1024), // leave room for adaptive thinking before the answer
            system = request.System,
            messages = new object[] { new { role = "user", content = request.Prompt } },
        };
        var json = await PostJsonAsync(url, body, h => { h.Add("x-api-key", key); h.Add("anthropic-version", "2023-06-01"); }, ct);
        if (json["stop_reason"]?.GetValue<string>() == "refusal")
            throw new InvalidOperationException("Anthropic declined the request (stop_reason=refusal).");
        var text = string.Concat((json["content"] as JsonArray ?? [])
            .Where(b => b?["type"]?.GetValue<string>() == "text")
            .Select(b => b?["text"]?.GetValue<string>() ?? ""));
        return new ChatResult(text, Name, model, json["usage"]?["input_tokens"]?.GetValue<int>() ?? 0, json["usage"]?["output_tokens"]?.GetValue<int>() ?? 0);
    }
}

/// <summary>Google Gemini (generativelanguage.googleapis.com): batchEmbedContents + generateContent.</summary>
public sealed class GeminiProvider(IHttpClientFactory http, AiCredentialResolver creds) : HttpAiProviderBase(http, creds), IEmbeddingProvider, IChatProvider
{
    public string Name => AiProviderNames.Gemini;
    public bool IsLocal(AiProviderConfig config) => false;
    private static string Base(AiProviderConfig c) => TrimSlash(string.IsNullOrWhiteSpace(c.Endpoint) ? "https://generativelanguage.googleapis.com/v1beta" : c.Endpoint);
    private static string ModelPath(string model) => model.StartsWith("models/", StringComparison.Ordinal) ? model : "models/" + model;

    public async Task<(IReadOnlyList<float[]> Vectors, int InputTokens)> EmbedAsync(AiProviderConfig config, IReadOnlyList<string> texts, CancellationToken ct)
    {
        var key = await RequireKeyAsync(config, Name, ct);
        var model = ModelPath(string.IsNullOrWhiteSpace(config.Model) ? "gemini-embedding-001" : config.Model);
        var requests = texts.Select(t =>
        {
            var r = new Dictionary<string, object?> { ["model"] = model, ["content"] = new { parts = new[] { new { text = t } } } };
            if (config.Dimensions is > 0) r["outputDimensionality"] = config.Dimensions;
            return r;
        }).ToList();
        var json = await PostJsonAsync($"{Base(config)}/{model}:batchEmbedContents", new { requests }, h => h.Add("x-goog-api-key", key), ct);
        var vectors = (json["embeddings"] as JsonArray ?? []).Select(e => OllamaProvider.ToVector(e?["values"])).ToList();
        if (vectors.Count != texts.Count) throw new InvalidOperationException($"Gemini returned {vectors.Count} embeddings for {texts.Count} inputs.");
        return (vectors, 0);
    }

    public async Task<ChatResult> CompleteAsync(AiProviderConfig config, ChatRequest request, CancellationToken ct)
    {
        var key = await RequireKeyAsync(config, Name, ct);
        var modelName = string.IsNullOrWhiteSpace(config.Model) ? "gemini-2.5-flash" : config.Model;
        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = request.System } } },
            contents = new[] { new { role = "user", parts = new[] { new { text = request.Prompt } } } },
            generationConfig = new { temperature = request.Temperature, maxOutputTokens = request.MaxTokens },
        };
        var json = await PostJsonAsync($"{Base(config)}/{ModelPath(modelName)}:generateContent", body, h => h.Add("x-goog-api-key", key), ct);
        var parts = json["candidates"]?[0]?["content"]?["parts"] as JsonArray ?? [];
        var text = string.Concat(parts.Select(p => p?["text"]?.GetValue<string>() ?? ""));
        var usage = json["usageMetadata"];
        return new ChatResult(text, Name, modelName, usage?["promptTokenCount"]?.GetValue<int>() ?? 0, usage?["candidatesTokenCount"]?.GetValue<int>() ?? 0);
    }
}
