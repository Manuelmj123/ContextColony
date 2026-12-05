using System.Text.Json;
using ContextColony.Application.AI;
using ContextColony.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace ContextColony.Infrastructure.AI;

/// <summary>
/// AI settings persisted in system_settings["ai"] (JSON). When nothing has been saved yet the defaults come
/// from configuration section <c>Ai</c> (bound onto <see cref="AiSettings"/>), so a deployment can be fully
/// configured through environment variables (e.g. <c>Ai__Embedding__Provider=ollama</c>).
/// Cached in memory for a few seconds because every embedding/chat call reads it.
/// </summary>
public sealed class AiSettingsStore(NpgsqlDataSource dataSource, IConfiguration configuration) : IAiSettingsStore
{
    public const string SettingsKey = "ai";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(15);
    private readonly Lock _gate = new();
    private (AiSettings Value, DateTimeOffset At)? _cache;

    public async Task<AiSettings> GetAsync(CancellationToken ct = default)
    {
        lock (_gate)
            if (_cache is { } c && DateTimeOffset.UtcNow - c.At < CacheTtl) return Clone(c.Value);

        AiSettings? settings = null;
        await using (var cmd = dataSource.CreateCommand("SELECT value::text FROM system_settings WHERE key = @k"))
        {
            cmd.Parameters.AddWithValue("k", SettingsKey);
            if (await cmd.ExecuteScalarAsync(ct) is string json)
            {
                try { settings = JsonSerializer.Deserialize<AiSettings>(json, AiJson.Options); }
                catch (JsonException) { settings = null; }
            }
        }
        settings ??= Defaults();
        Normalize(settings);
        lock (_gate) _cache = (settings, DateTimeOffset.UtcNow);
        return Clone(settings);
    }

    public async Task SaveAsync(AiSettings settings, CancellationToken ct = default)
    {
        Normalize(settings);
        var json = JsonSerializer.Serialize(settings, AiJson.Options);
        await using var cmd = dataSource.CreateCommand(
            "INSERT INTO system_settings (key, value, updated_at) VALUES (@k, @v::jsonb, now()) " +
            "ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value, updated_at = now()");
        cmd.Parameters.AddWithValue("k", SettingsKey);
        cmd.Parameters.AddWithValue("v", json);
        await cmd.ExecuteNonQueryAsync(ct);
        lock (_gate) _cache = (Clone(settings), DateTimeOffset.UtcNow);
    }

    /// <summary>Configuration-bound defaults (section "Ai"); falls back to the built-in offline defaults.</summary>
    public AiSettings Defaults()
    {
        var s = new AiSettings();
        configuration.GetSection("Ai").Bind(s);
        return s;
    }

    private static void Normalize(AiSettings s)
    {
        s.Embedding ??= new AiProviderConfig { Provider = AiProviderNames.Builtin, Model = AiProviderNames.BuiltinModel, Dimensions = BuiltinEmbeddingProvider.DefaultDimensions };
        s.Summarization ??= new AiProviderConfig { Provider = AiProviderNames.None };
        s.Extraction ??= new AiProviderConfig { Provider = AiProviderNames.None };
        s.Rerank ??= new AiProviderConfig { Provider = AiProviderNames.None };
        foreach (var c in new[] { s.Embedding, s.Summarization, s.Extraction, s.Rerank }) NormalizeConfig(c);
        if (AiProviderNames.IsNone(s.Embedding.Provider)) s.Embedding.Provider = AiProviderNames.Builtin;
        if (s.Embedding.Provider == AiProviderNames.Builtin)
        {
            s.Embedding.Model = AiProviderNames.BuiltinModel;
            s.Embedding.Dimensions = s.Embedding.Dimensions is >= 32 and <= 4096 ? s.Embedding.Dimensions : BuiltinEmbeddingProvider.DefaultDimensions;
        }
        s.MaxConcurrency = Math.Clamp(s.MaxConcurrency, 1, 64);
        s.EmbeddingBatchSize = Math.Clamp(s.EmbeddingBatchSize, 1, 2048);
        if (s.MonthlyBudgetUsd < 0) s.MonthlyBudgetUsd = 0;
    }

    /// <summary>Treats "" as unset (docker compose passes unset variables as empty strings) and normalizes the provider name.</summary>
    public static AiProviderConfig NormalizeConfig(AiProviderConfig c)
    {
        c.Provider = string.IsNullOrWhiteSpace(c.Provider) ? AiProviderNames.None : c.Provider.Trim().ToLowerInvariant();
        c.Model = c.Model?.Trim() ?? "";
        c.Endpoint = string.IsNullOrWhiteSpace(c.Endpoint) ? null : c.Endpoint.Trim();
        c.ApiKeyEnvVar = string.IsNullOrWhiteSpace(c.ApiKeyEnvVar) ? null : c.ApiKeyEnvVar.Trim();
        c.ApiVersion = string.IsNullOrWhiteSpace(c.ApiVersion) ? null : c.ApiVersion.Trim();
        if (c.Dimensions is <= 0) c.Dimensions = null;
        return c;
    }

    private static AiSettings Clone(AiSettings s) => JsonSerializer.Deserialize<AiSettings>(JsonSerializer.Serialize(s, AiJson.Options), AiJson.Options)!;
}

/// <summary>Looks up provider adapters by their configuration name.</summary>
public sealed class AiProviderRegistry(IEnumerable<IEmbeddingProvider> embedding, IEnumerable<IChatProvider> chat)
{
    private readonly Dictionary<string, IEmbeddingProvider> _embedding = embedding.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IChatProvider> _chat = chat.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

    public IEmbeddingProvider? Embedding(string? name) => name is not null && _embedding.TryGetValue(name.Trim(), out var p) ? p : null;
    public IChatProvider? Chat(string? name) => name is not null && _chat.TryGetValue(name.Trim(), out var p) ? p : null;
    public IEmbeddingProvider Builtin => _embedding[AiProviderNames.Builtin];
}

/// <summary>
/// Cross-cutting runtime shared by the embedding and chat facades: process-wide concurrency limit,
/// response cache (ai_cache), usage/cost accounting (ai_usage) and the monthly budget check.
/// Everything is persisted with raw SQL on its own connection so AI calls never flush a caller's
/// pending EF Core changes.
/// </summary>
public sealed class AiRuntime(NpgsqlDataSource dataSource, ILogger<AiRuntime> logger)
{
    private readonly Lock _gate = new();
    private SemaphoreSlim _semaphore = new(4, 4);
    private int _semaphoreSize = 4;
    private (decimal Cost, DateTimeOffset At)? _monthCost;

    public async Task<T> ThrottleAsync<T>(int maxConcurrency, Func<Task<T>> action, CancellationToken ct)
    {
        SemaphoreSlim sem;
        lock (_gate)
        {
            if (_semaphoreSize != maxConcurrency) { _semaphore = new SemaphoreSlim(maxConcurrency, maxConcurrency); _semaphoreSize = maxConcurrency; }
            sem = _semaphore;
        }
        await sem.WaitAsync(ct);
        try { return await action(); }
        finally { sem.Release(); }
    }

    public static DateTimeOffset MonthStart(DateTimeOffset now) => new(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task<decimal> GetMonthToDateCostAsync(CancellationToken ct)
    {
        lock (_gate)
            if (_monthCost is { } c && DateTimeOffset.UtcNow - c.At < TimeSpan.FromSeconds(30)) return c.Cost;
        await using var cmd = dataSource.CreateCommand("SELECT COALESCE(SUM(estimated_cost_usd), 0) FROM ai_usage WHERE created_at >= @since");
        cmd.Parameters.AddWithValue("since", MonthStart(DateTimeOffset.UtcNow));
        var cost = Convert.ToDecimal(await cmd.ExecuteScalarAsync(ct) ?? 0m);
        lock (_gate) _monthCost = (cost, DateTimeOffset.UtcNow);
        return cost;
    }

    /// <summary>True when month-to-date spend has reached the configured budget (external calls are then refused).</summary>
    public async Task<bool> IsOverBudgetAsync(AiSettings settings, CancellationToken ct)
    {
        var cost = await GetMonthToDateCostAsync(ct);
        if (cost < settings.MonthlyBudgetUsd) return false;
        logger.LogWarning("AI monthly budget exhausted ({Cost:F4} USD of {Budget:F2} USD): external AI calls are refused until next month.", cost, settings.MonthlyBudgetUsd);
        return true;
    }

    public async Task RecordUsageAsync(Guid? workspaceId, string provider, string model, AiOperation op, int inputTokens, int outputTokens, decimal cost, bool cacheHit, CancellationToken ct)
    {
        try
        {
            await using var cmd = dataSource.CreateCommand(
                "INSERT INTO ai_usage (id, workspace_id, provider, model, operation, input_tokens, output_tokens, estimated_cost_usd, cache_hit, created_at) " +
                "VALUES (@id, @ws, @p, @m, @op, @in, @out, @cost, @hit, now())");
            cmd.Parameters.AddWithValue("id", Guid.NewGuid());
            cmd.Parameters.Add(new NpgsqlParameter("ws", NpgsqlDbType.Uuid) { Value = workspaceId is { } w && w != Guid.Empty ? w : DBNull.Value });
            cmd.Parameters.AddWithValue("p", provider);
            cmd.Parameters.AddWithValue("m", model);
            cmd.Parameters.AddWithValue("op", (int)op);
            cmd.Parameters.AddWithValue("in", inputTokens);
            cmd.Parameters.AddWithValue("out", outputTokens);
            cmd.Parameters.AddWithValue("cost", decimal.Round(cost, 6));
            cmd.Parameters.AddWithValue("hit", cacheHit);
            await cmd.ExecuteNonQueryAsync(ct);
            if (cost > 0) lock (_gate) if (_monthCost is { } c) _monthCost = (c.Cost + cost, c.At);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to record AI usage");
        }
    }

    public async Task<Dictionary<string, string>> CacheGetAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (keys.Count == 0) return result;
        await using var cmd = dataSource.CreateCommand("SELECT key, value FROM ai_cache WHERE key = ANY(@keys)");
        cmd.Parameters.AddWithValue("keys", keys.Distinct().ToArray());
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result[r.GetString(0)] = r.GetString(1);
        return result;
    }

    public async Task CachePutAsync(AiOperation op, string model, IReadOnlyDictionary<string, string> entries, CancellationToken ct)
    {
        if (entries.Count == 0) return;
        try
        {
            await using var cmd = dataSource.CreateCommand(
                "INSERT INTO ai_cache (key, operation, model, value, created_at) " +
                "SELECT k, @op, @model, v, now() FROM unnest(@keys::text[], @vals::text[]) AS t(k, v) ON CONFLICT (key) DO NOTHING");
            cmd.Parameters.AddWithValue("op", (int)op);
            cmd.Parameters.AddWithValue("model", model);
            cmd.Parameters.AddWithValue("keys", entries.Keys.ToArray());
            cmd.Parameters.AddWithValue("vals", entries.Values.ToArray());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to write AI cache");
        }
    }

    /// <summary>True if any stored code/knowledge vector was produced by the given embedding model.</summary>
    public async Task<bool> VectorsExistAsync(string model, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM code_symbols WHERE embedding_model = @m) OR EXISTS (SELECT 1 FROM knowledge_entries WHERE embedding_model = @m)");
        cmd.Parameters.AddWithValue("m", model);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }
}
