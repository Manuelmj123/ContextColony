using ContextColony.Domain.Enums;

namespace ContextColony.Application.AI;

/// <summary>Configuration for one AI operation. Persisted (as part of <see cref="AiSettings"/>) in system_settings["ai"].</summary>
public sealed class AiProviderConfig
{
    /// <summary>builtin | ollama | openai | azure-openai | anthropic | gemini | openai-compatible | none</summary>
    public string Provider { get; set; } = "builtin";
    public string Model { get; set; } = "";
    public string? Endpoint { get; set; }
    /// <summary>Id of a stored <c>Credential</c> holding the API key.</summary>
    public Guid? CredentialId { get; set; }
    /// <summary>Alternatively read the key from this environment variable (e.g. OPENAI_API_KEY).</summary>
    public string? ApiKeyEnvVar { get; set; }
    public int? Dimensions { get; set; }
    public string? ApiVersion { get; set; } // azure
    /// <summary>USD per 1M input/output tokens, used for cost estimation.</summary>
    public decimal InputCostPerMillion { get; set; }
    public decimal OutputCostPerMillion { get; set; }
}

public sealed class AiSettings
{
    public AiProviderConfig Embedding { get; set; } = new() { Provider = "builtin", Model = "builtin-hash-v1", Dimensions = 384 };
    public AiProviderConfig Summarization { get; set; } = new() { Provider = "none" };
    public AiProviderConfig Extraction { get; set; } = new() { Provider = "none" };
    public AiProviderConfig Rerank { get; set; } = new() { Provider = "none" };
    public decimal MonthlyBudgetUsd { get; set; } = 10m;
    public int MaxConcurrency { get; set; } = 4;
    public bool CacheEnabled { get; set; } = true;
    public int EmbeddingBatchSize { get; set; } = 64;
}

public interface IAiSettingsStore
{
    Task<AiSettings> GetAsync(CancellationToken ct = default);
    Task SaveAsync(AiSettings settings, CancellationToken ct = default);
}

public sealed record EmbeddingResult(IReadOnlyList<float[]> Vectors, string Model, int Dimensions);

/// <summary>
/// Embedding facade: applies provider selection, privacy policy (source code never sent to external
/// providers unless the workspace allows it — falls back to the local builtin model), caching,
/// batching, retries, concurrency and budget limits. The returned <c>Model</c> is stored next to each vector;
/// similarity search only compares vectors of the same model.
/// </summary>
public interface IEmbeddingService
{
    Task<EmbeddingResult> EmbedAsync(IReadOnlyList<string> texts, Guid? workspaceId, bool containsSourceCode, CancellationToken ct = default);
    /// <summary>The model id currently used for queries in this workspace (to match stored vectors).</summary>
    Task<string> GetActiveModelAsync(Guid? workspaceId, bool containsSourceCode, CancellationToken ct = default);
}

public sealed record ChatRequest(string System, string Prompt, AiOperation Operation, Guid? WorkspaceId, bool ContainsSourceCode, int MaxTokens = 800, double Temperature = 0.1);
public sealed record ChatResult(string Text, string Provider, string Model, int InputTokens, int OutputTokens);

public interface IChatService
{
    /// <summary>Returns null when no provider is configured for the operation, privacy policy forbids it, or budget is exhausted. Callers MUST fall back to deterministic behavior.</summary>
    Task<ChatResult?> CompleteAsync(ChatRequest request, CancellationToken ct = default);
    Task<bool> IsAvailableAsync(AiOperation operation, Guid? workspaceId, bool containsSourceCode, CancellationToken ct = default);
}

/// <summary>Low-level provider adapters (extensibility point).</summary>
public interface IEmbeddingProvider
{
    string Name { get; } // matches AiProviderConfig.Provider
    bool IsLocal(AiProviderConfig config);
    Task<(IReadOnlyList<float[]> Vectors, int InputTokens)> EmbedAsync(AiProviderConfig config, IReadOnlyList<string> texts, CancellationToken ct);
}

public interface IChatProvider
{
    string Name { get; }
    bool IsLocal(AiProviderConfig config);
    Task<ChatResult> CompleteAsync(AiProviderConfig config, ChatRequest request, CancellationToken ct);
}

public sealed record AiUsageSummary(decimal MonthToDateCostUsd, decimal MonthlyBudgetUsd, long MonthInputTokens, long MonthOutputTokens, int CacheHits, IReadOnlyList<AiUsageByDay> Daily);
public sealed record AiUsageByDay(DateOnly Day, string Operation, long InputTokens, long OutputTokens, decimal CostUsd);

public interface IAiUsageService
{
    Task<AiUsageSummary> GetSummaryAsync(Guid? workspaceId, int days, CancellationToken ct = default);
    /// <summary>Test connectivity of a provider config (used by onboarding/settings).</summary>
    Task<(bool Ok, string Message)> TestAsync(AiOperation operation, AiProviderConfig config, CancellationToken ct = default);
}
