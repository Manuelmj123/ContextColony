using System.Text.Json;
using ContextColony.Application.AI;
using ContextColony.Domain.Enums;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace ContextColony.Infrastructure.AI;

/// <summary>
/// Embedding facade. Decision order for every call:
/// <list type="number">
/// <item>Configured provider (builtin when "none"/unknown).</item>
/// <item>Privacy: if the text contains source code, the provider is not local, and the workspace has not opted in
/// (<c>AllowSourceToExternalProviders</c>) → the local builtin model is used instead. Nothing leaves the machine.</item>
/// <item>Budget: if month-to-date spend ≥ <c>MonthlyBudgetUsd</c> → builtin (warning logged).</item>
/// <item>Cache (sha256 of provider|model|dims|text in ai_cache), batching, process-wide concurrency limit.</item>
/// <item>Failure of the configured provider: fall back to builtin for this call ONLY if no vectors of the configured
/// model exist yet. Otherwise the call throws — silently mixing two vector spaces would make similarity search
/// meaningless (rows are always filtered by <c>embedding_model</c>, so mixed rows would just disappear from search).</item>
/// </list>
/// The returned <see cref="EmbeddingResult.Model"/> must be stored next to each vector.
/// </summary>
public sealed class EmbeddingService(
    IAiSettingsStore settingsStore, AiProviderRegistry registry, AiRuntime runtime, NpgsqlDataSource dataSource,
    ILogger<EmbeddingService> logger) : IEmbeddingService
{
    private sealed record Plan(IEmbeddingProvider Provider, AiProviderConfig Config, string ModelId, bool External);

    public static string ModelIdFor(string provider, string? model) =>
        provider == AiProviderNames.Builtin ? AiProviderNames.BuiltinModel : $"{provider}:{(string.IsNullOrWhiteSpace(model) ? "default" : model)}";

    public async Task<string> GetActiveModelAsync(Guid? workspaceId, bool containsSourceCode, CancellationToken ct = default)
    {
        var settings = await settingsStore.GetAsync(ct);
        return (await PlanAsync(settings, workspaceId, containsSourceCode, ct)).ModelId;
    }

    public async Task<EmbeddingResult> EmbedAsync(IReadOnlyList<string> texts, Guid? workspaceId, bool containsSourceCode, CancellationToken ct = default)
    {
        var settings = await settingsStore.GetAsync(ct);
        var plan = await PlanAsync(settings, workspaceId, containsSourceCode, ct);
        if (!plan.External) return await EmbedBuiltinAsync(plan.Config, texts, ct);
        try
        {
            return await EmbedExternalAsync(settings, plan, texts, workspaceId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (await runtime.VectorsExistAsync(plan.ModelId, ct))
                throw new InvalidOperationException(
                    $"Embedding provider '{plan.Config.Provider}' failed and vectors of model '{plan.ModelId}' already exist; refusing to mix embedding models. {ex.Message}", ex);
            logger.LogWarning(ex, "Embedding provider {Provider} failed; no vectors of {Model} exist yet, falling back to the builtin model for this call.", plan.Config.Provider, plan.ModelId);
            return await EmbedBuiltinAsync(BuiltinConfig(settings), texts, ct);
        }
    }

    private async Task<Plan> PlanAsync(AiSettings settings, Guid? workspaceId, bool containsSourceCode, CancellationToken ct)
    {
        var cfg = settings.Embedding;
        var name = cfg.Provider;
        if (AiProviderNames.IsNone(name) || name == AiProviderNames.Builtin) return BuiltinPlan(settings);
        var provider = registry.Embedding(name);
        if (provider is null)
        {
            logger.LogWarning("Unknown embedding provider '{Provider}', using builtin.", name);
            return BuiltinPlan(settings);
        }
        if (!provider.IsLocal(cfg))
        {
            if (containsSourceCode && !(await WorkspaceSettingsReader.GetAsync(dataSource, workspaceId, ct)).AllowSourceToExternalProviders)
                return BuiltinPlan(settings);
            if (await runtime.IsOverBudgetAsync(settings, ct)) return BuiltinPlan(settings);
        }
        return new Plan(provider, cfg, ModelIdFor(provider.Name, cfg.Model), External: true);
    }

    private static AiProviderConfig BuiltinConfig(AiSettings s) =>
        s.Embedding.Provider == AiProviderNames.Builtin
            ? s.Embedding
            : new AiProviderConfig { Provider = AiProviderNames.Builtin, Model = AiProviderNames.BuiltinModel, Dimensions = BuiltinEmbeddingProvider.DefaultDimensions };

    private Plan BuiltinPlan(AiSettings s) => new(registry.Builtin, BuiltinConfig(s), AiProviderNames.BuiltinModel, External: false);

    private async Task<EmbeddingResult> EmbedBuiltinAsync(AiProviderConfig cfg, IReadOnlyList<string> texts, CancellationToken ct)
    {
        var (vectors, _) = await registry.Builtin.EmbedAsync(cfg, texts, ct);
        return new EmbeddingResult(vectors, AiProviderNames.BuiltinModel, cfg.Dimensions ?? BuiltinEmbeddingProvider.DefaultDimensions);
    }

    private async Task<EmbeddingResult> EmbedExternalAsync(AiSettings settings, Plan plan, IReadOnlyList<string> texts, Guid? workspaceId, CancellationToken ct)
    {
        var cfg = plan.Config;
        var vectors = new float[]?[texts.Count];
        var keys = texts.Select(t => AiJson.Sha256($"emb|{plan.ModelId}|{cfg.Dimensions}|{t}")).ToArray();

        var cacheHits = 0;
        var savedTokens = 0;
        if (settings.CacheEnabled && texts.Count > 0)
        {
            var cached = await runtime.CacheGetAsync(keys, ct);
            for (var i = 0; i < texts.Count; i++)
            {
                if (!cached.TryGetValue(keys[i], out var json)) continue;
                try { vectors[i] = JsonSerializer.Deserialize<float[]>(json); cacheHits++; savedTokens += AiJson.EstimateTokens(texts[i]); }
                catch (JsonException) { /* corrupt entry: recompute */ }
            }
        }

        var missing = Enumerable.Range(0, texts.Count).Where(i => vectors[i] is null).ToList();
        var batches = missing.Chunk(settings.EmbeddingBatchSize).ToList();
        var newCache = new Dictionary<string, string>(StringComparer.Ordinal);
        await Task.WhenAll(batches.Select(async batch =>
        {
            var input = batch.Select(i => texts[i]).ToList();
            var (vecs, tokens) = await runtime.ThrottleAsync(settings.MaxConcurrency, () => plan.Provider.EmbedAsync(cfg, input, ct), ct);
            if (tokens <= 0) tokens = input.Sum(AiJson.EstimateTokens);
            var cost = tokens * cfg.InputCostPerMillion / 1_000_000m;
            await runtime.RecordUsageAsync(workspaceId, cfg.Provider, cfg.Model, AiOperation.Embedding, tokens, 0, cost, false, ct);
            lock (newCache)
            {
                for (var j = 0; j < batch.Length; j++)
                {
                    vectors[batch[j]] = vecs[j];
                    newCache[keys[batch[j]]] = JsonSerializer.Serialize(vecs[j]);
                }
            }
        }));

        if (cacheHits > 0) await runtime.RecordUsageAsync(workspaceId, cfg.Provider, cfg.Model, AiOperation.Embedding, savedTokens, 0, 0m, true, ct);
        if (settings.CacheEnabled) await runtime.CachePutAsync(AiOperation.Embedding, plan.ModelId, newCache, ct);

        var result = vectors.Select(v => v!).ToList();
        var dims = result.Count > 0 ? result[0].Length : cfg.Dimensions ?? 0;
        if (result.Any(v => v.Length != dims)) throw new InvalidOperationException("Embedding provider returned vectors of inconsistent dimensions.");
        return new EmbeddingResult(result, plan.ModelId, dims);
    }
}

/// <summary>
/// Chat-completion facade for optional LLM features (summaries, extraction, rerank). Returns null whenever the
/// feature is unconfigured, forbidden by the privacy policy, over budget, or the provider fails — LLMs are an
/// enhancement in ContextColony, never a dependency, so every caller has a deterministic fallback.
/// </summary>
public sealed class ChatService(
    IAiSettingsStore settingsStore, AiProviderRegistry registry, AiRuntime runtime, NpgsqlDataSource dataSource,
    ILogger<ChatService> logger) : IChatService
{
    public static AiProviderConfig? ConfigFor(AiSettings s, AiOperation op) => op switch
    {
        AiOperation.Summarization => s.Summarization,
        AiOperation.Extraction => s.Extraction,
        AiOperation.Rerank => s.Rerank,
        _ => null,
    };

    public async Task<bool> IsAvailableAsync(AiOperation operation, Guid? workspaceId, bool containsSourceCode, CancellationToken ct = default)
    {
        var settings = await settingsStore.GetAsync(ct);
        return await ResolveAsync(settings, operation, workspaceId, containsSourceCode, ct) is not null;
    }

    private async Task<(IChatProvider Provider, AiProviderConfig Config, bool Local)?> ResolveAsync(AiSettings settings, AiOperation op, Guid? workspaceId, bool containsSourceCode, CancellationToken ct)
    {
        var cfg = ConfigFor(settings, op);
        if (cfg is null || AiProviderNames.IsNone(cfg.Provider) || cfg.Provider == AiProviderNames.Builtin) return null;
        var provider = registry.Chat(cfg.Provider);
        if (provider is null) return null;
        var local = provider.IsLocal(cfg);
        if (!local)
        {
            if (containsSourceCode && !(await WorkspaceSettingsReader.GetAsync(dataSource, workspaceId, ct)).AllowSourceToExternalProviders) return null;
            if (await runtime.IsOverBudgetAsync(settings, ct)) return null;
        }
        return (provider, cfg, local);
    }

    public async Task<ChatResult?> CompleteAsync(ChatRequest request, CancellationToken ct = default)
    {
        var settings = await settingsStore.GetAsync(ct);
        var resolved = await ResolveAsync(settings, request.Operation, request.WorkspaceId, request.ContainsSourceCode, ct);
        if (resolved is not { } r) return null;
        var model = string.IsNullOrWhiteSpace(r.Config.Model) ? "default" : r.Config.Model;
        var key = AiJson.Sha256($"chat|{r.Config.Provider}|{model}|{request.MaxTokens}|{request.Temperature}|{request.System}\n\u0000{request.Prompt}");

        if (settings.CacheEnabled)
        {
            var cached = await runtime.CacheGetAsync([key], ct);
            if (cached.TryGetValue(key, out var text))
            {
                await runtime.RecordUsageAsync(request.WorkspaceId, r.Config.Provider, model, request.Operation, AiJson.EstimateTokens(request.System + request.Prompt), AiJson.EstimateTokens(text), 0m, true, ct);
                return new ChatResult(text, r.Config.Provider, model, 0, 0);
            }
        }

        ChatResult result;
        try
        {
            result = await runtime.ThrottleAsync(settings.MaxConcurrency, () => r.Provider.CompleteAsync(r.Config, request, ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Chat provider {Provider} failed for {Operation}; continuing without AI.", r.Config.Provider, request.Operation);
            return null;
        }
        var inTok = result.InputTokens > 0 ? result.InputTokens : AiJson.EstimateTokens(request.System + request.Prompt);
        var outTok = result.OutputTokens > 0 ? result.OutputTokens : AiJson.EstimateTokens(result.Text);
        var cost = (inTok * r.Config.InputCostPerMillion + outTok * r.Config.OutputCostPerMillion) / 1_000_000m;
        await runtime.RecordUsageAsync(request.WorkspaceId, r.Config.Provider, result.Model, request.Operation, inTok, outTok, cost, false, ct);
        if (settings.CacheEnabled && !string.IsNullOrWhiteSpace(result.Text))
            await runtime.CachePutAsync(request.Operation, result.Model, new Dictionary<string, string> { [key] = result.Text }, ct);
        return result with { InputTokens = inTok, OutputTokens = outTok };
    }
}

/// <summary>AI spend/usage reporting and provider connectivity tests for the settings screen.</summary>
public sealed class AiUsageService(IAiSettingsStore settingsStore, AiProviderRegistry registry, NpgsqlDataSource dataSource) : IAiUsageService
{
    public async Task<AiUsageSummary> GetSummaryAsync(Guid? workspaceId, int days, CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 366);
        var settings = await settingsStore.GetAsync(ct);
        var wsParam = new NpgsqlParameter("ws", NpgsqlDbType.Uuid) { Value = workspaceId is { } w ? w : DBNull.Value };

        decimal cost = 0; long inTok = 0, outTok = 0; int hits = 0;
        await using (var cmd = dataSource.CreateCommand(
            "SELECT COALESCE(SUM(estimated_cost_usd),0), COALESCE(SUM(input_tokens),0)::bigint, COALESCE(SUM(output_tokens),0)::bigint, COUNT(*) FILTER (WHERE cache_hit)::int " +
            "FROM ai_usage WHERE created_at >= @since AND (@ws::uuid IS NULL OR workspace_id = @ws)"))
        {
            cmd.Parameters.AddWithValue("since", AiRuntime.MonthStart(DateTimeOffset.UtcNow));
            cmd.Parameters.Add(wsParam);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) { cost = r.GetDecimal(0); inTok = r.GetInt64(1); outTok = r.GetInt64(2); hits = r.GetInt32(3); }
        }

        var daily = new List<AiUsageByDay>();
        await using (var cmd = dataSource.CreateCommand(
            "SELECT (created_at AT TIME ZONE 'UTC')::date, operation, SUM(input_tokens)::bigint, SUM(output_tokens)::bigint, SUM(estimated_cost_usd) " +
            "FROM ai_usage WHERE created_at >= @since AND (@ws::uuid IS NULL OR workspace_id = @ws) GROUP BY 1, 2 ORDER BY 1, 2"))
        {
            cmd.Parameters.AddWithValue("since", new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero).AddDays(-(days - 1)));
            cmd.Parameters.Add(new NpgsqlParameter("ws", NpgsqlDbType.Uuid) { Value = workspaceId is { } w2 ? w2 : DBNull.Value });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                daily.Add(new AiUsageByDay(r.GetFieldValue<DateOnly>(0), ((AiOperation)r.GetInt32(1)).ToString(), r.GetInt64(2), r.GetInt64(3), r.GetDecimal(4)));
        }
        return new AiUsageSummary(cost, settings.MonthlyBudgetUsd, inTok, outTok, hits, daily);
    }

    public async Task<(bool Ok, string Message)> TestAsync(AiOperation operation, AiProviderConfig config, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            config = AiSettingsStore.NormalizeConfig(config);
            if (operation == AiOperation.Embedding)
            {
                var provider = registry.Embedding(AiProviderNames.IsNone(config.Provider) ? AiProviderNames.Builtin : config.Provider);
                if (provider is null) return (false, $"Unknown embedding provider '{config.Provider}'.");
                var (vectors, _) = await provider.EmbedAsync(config, ["hello world"], cts.Token);
                return vectors.Count == 1 && vectors[0].Length > 0
                    ? (true, $"OK — {provider.Name} returned a {vectors[0].Length}-dimensional vector{(provider.IsLocal(config) ? " (local provider)" : "")}.")
                    : (false, "Provider returned no vector.");
            }
            if (AiProviderNames.IsNone(config.Provider)) return (true, "Disabled (provider 'none'): deterministic fallbacks are used.");
            var chat = registry.Chat(config.Provider);
            if (chat is null) return (false, $"Provider '{config.Provider}' does not support chat completions.");
            var result = await chat.CompleteAsync(config, new ChatRequest("You are a connectivity check.", "Reply with the single word OK.", operation, null, false, 16, 0), cts.Token);
            var reply = result.Text.Trim();
            return (true, $"OK — {result.Provider}/{result.Model} replied \"{(reply.Length > 60 ? reply[..60] : reply)}\".");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
