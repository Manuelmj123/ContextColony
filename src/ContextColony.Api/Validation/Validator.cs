using System.Net.Mail;
using System.Text.RegularExpressions;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;

namespace ContextColony.Api.Validation;

/// <summary>
/// Tiny fluent validator producing RFC 7807 validation problems (400 with an <c>errors</c> map).
/// Validation is explicit at the API edge: everything behind it (git CLI, SQL, LLM prompts) receives checked input.
/// </summary>
public sealed partial class Validator
{
    private readonly Dictionary<string, List<string>> _errors = new(StringComparer.OrdinalIgnoreCase);

    public bool IsValid => _errors.Count == 0;

    public Validator Error(string field, string message)
    {
        if (!_errors.TryGetValue(field, out var list)) _errors[field] = list = [];
        list.Add(message);
        return this;
    }

    public IResult ToProblem() => Results.ValidationProblem(_errors.ToDictionary(e => e.Key, e => e.Value.ToArray()), title: "Validation failed");

    public string Text(string field, string? value, int min, int max)
    {
        var v = value?.Trim() ?? "";
        if (v.Length < min) Error(field, min <= 1 ? $"{field} is required." : $"{field} must be at least {min} characters.");
        else if (v.Length > max) Error(field, $"{field} must be at most {max} characters.");
        else if (v.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t')) Error(field, $"{field} contains control characters.");
        return v;
    }

    public string? OptionalText(string field, string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Text(field, value, 1, max);
    }

    public string Email(string field, string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        if (v.Length is < 3 or > 320 || !MailAddress.TryCreate(v, out var addr) || addr.Address != v) Error(field, "A valid email address is required.");
        return v;
    }

    public string Password(string field, string? value)
    {
        var v = value ?? "";
        if (v.Length < 8) Error(field, "Password must be at least 8 characters.");
        else if (v.Length > 256) Error(field, "Password must be at most 256 characters.");
        return v;
    }

    public void Enum<T>(string field, T value) where T : struct, System.Enum
    {
        if (!System.Enum.IsDefined(value)) Error(field, $"Invalid value. Allowed: {string.Join(", ", System.Enum.GetNames<T>())}.");
    }

    /// <summary>Repository names are used as identifiers by agents ("orders-api"), so keep them simple.</summary>
    public string RepositoryName(string field, string? value)
    {
        var v = Text(field, value, 1, 100);
        if (v.Length > 0 && !RepoNameRegex().IsMatch(v)) Error(field, "Use letters, digits, '.', '_', '-' or spaces; must start with a letter or digit.");
        return v;
    }

    /// <summary>
    /// Branch names reach the git CLI as arguments; disallow anything that could be parsed as an option (leading '-')
    /// or a revision expression ('..', '~', '^', ':' …).
    /// </summary>
    public string Branch(string field, string? value)
    {
        var v = string.IsNullOrWhiteSpace(value) ? "main" : value.Trim();
        if (v.Length > 200 || !BranchRegex().IsMatch(v) || v.Contains("..") || v.StartsWith('-') || v.EndsWith('/') || v.EndsWith(".lock"))
            Error(field, "Invalid branch name.");
        return v;
    }

    /// <summary>Remote repositories: http(s) only, no embedded credentials (use the token field, which is stored encrypted).</summary>
    public string RemoteUrl(string field, string? value)
    {
        var v = (value ?? "").Trim();
        if (!Uri.TryCreate(v, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            Error(field, "Remote repositories need an http(s) clone URL, e.g. https://github.com/org/repo.git.");
        else if (!string.IsNullOrEmpty(uri.UserInfo))
            Error(field, "Do not embed credentials in the URL; provide a token instead (stored encrypted).");
        else if (v.Length > 1000) Error(field, "URL is too long.");
        return v;
    }

    public string? OptionalHttpUrl(string field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (!Uri.TryCreate(v, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            Error(field, "Must be an absolute http(s) URL.");
        return v;
    }

    public void Policy(string field, IndexingPolicy? policy)
    {
        if (policy is null) return;
        if (policy.MaxFileSizeKb is < 1 or > 10240) Error($"{field}.maxFileSizeKb", "Must be between 1 and 10240.");
        if (policy.SyncIntervalMinutes is < 1 or > 10080) Error($"{field}.syncIntervalMinutes", "Must be between 1 and 10080.");
        if (policy.IncludeGlobs.Count > 200 || policy.ExcludeGlobs.Count > 200) Error(field, "At most 200 globs.");
        if (policy.IncludeGlobs.Concat(policy.ExcludeGlobs).Any(g => string.IsNullOrWhiteSpace(g) || g.Length > 300)) Error(field, "Globs must be 1-300 characters.");
    }

    public void WorkspaceSettings(string field, WorkspaceSettings? s)
    {
        if (s is null) return;
        Enum($"{field}.reviewPolicy", s.ReviewPolicy);
        if (s.AutoAcceptMinConfidence is < 0 or > 1) Error($"{field}.autoAcceptMinConfidence", "Must be between 0 and 1.");
        if (s.DefaultContextTokenBudget is < 500 or > 64000) Error($"{field}.defaultContextTokenBudget", "Must be between 500 and 64000.");
        if (s.TelemetryRetentionDays is < 0 or > 3650) Error($"{field}.telemetryRetentionDays", "Must be between 0 and 3650.");
        if (s.RejectedKnowledgeRetentionDays is < 0 or > 3650) Error($"{field}.rejectedKnowledgeRetentionDays", "Must be between 0 and 3650.");
        if (s.ConsolidationIntervalMinutes is < 5 or > 10080) Error($"{field}.consolidationIntervalMinutes", "Must be between 5 and 10080.");
    }

    public static readonly string[] AiProviders = ["builtin", "ollama", "openai", "azure-openai", "anthropic", "gemini", "openai-compatible", "none"];

    public void AiProvider(string field, Application.AI.AiProviderConfig? c)
    {
        if (c is null) { Error(field, "Required."); return; }
        if (!AiProviders.Contains(c.Provider)) Error($"{field}.provider", $"Unknown provider. Allowed: {string.Join(", ", AiProviders)}.");
        if ((c.Model?.Length ?? 0) > 200) Error($"{field}.model", "Too long.");
        OptionalHttpUrl($"{field}.endpoint", c.Endpoint);
        if (c.ApiKeyEnvVar is { Length: > 0 } env && !EnvVarRegex().IsMatch(env)) Error($"{field}.apiKeyEnvVar", "Must be a valid environment variable name.");
        if (c.Dimensions is < 1 or > 8192) Error($"{field}.dimensions", "Must be between 1 and 8192.");
        if (c.InputCostPerMillion < 0 || c.OutputCostPerMillion < 0) Error($"{field}", "Costs must be non-negative.");
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._\- ]*$")]
    private static partial Regex RepoNameRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._/\-]+$")]
    private static partial Regex BranchRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex EnvVarRegex();
}

public static class Slug
{
    public static string From(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        var s = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (s.Length > 80) s = s[..80].TrimEnd('-');
        return s.Length == 0 ? "workspace" : s;
    }
}
