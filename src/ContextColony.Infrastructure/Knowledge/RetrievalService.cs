using ContextColony.Application.AI;
using ContextColony.Application.Contracts;
using ContextColony.Application.Knowledge;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ContextColony.Infrastructure.Knowledge;

/// <summary>
/// Hybrid retrieval over code symbols and knowledge entries.
/// <para>
/// Channels (each a separate, index-friendly SQL query returning a ranked id list):
/// <b>fulltext</b> — generated tsvector with a precise <c>websearch_to_tsquery('english')</c> plus a recall-oriented
/// OR-query of keywords (prefix-matched in the 'simple' config so "order" finds "orders"/"OrderService");
/// <b>identifier</b> — exact / suffix / substring / trigram-similarity matches of identifier-like tokens
/// (PascalCase, snake_case, kebab-case, paths, routes) against names, FQNs, file paths and routes;
/// <b>semantic</b> — pgvector cosine kNN restricted to vectors of the <i>same</i> embedding model and dimension;
/// <b>tags</b> — knowledge tag overlap. Results are fused with <see cref="RankingMath"/> (RRF + absolute strength),
/// then trust/feedback/freshness multipliers apply. Scores are 0..1 so callers can detect weak results.
/// </para>
/// </summary>
public sealed class RetrievalService(
    ColonyDbContext db, NpgsqlDataSource dataSource, IEmbeddingService embeddings, IContentSanitizer sanitizer,
    ILogger<RetrievalService> logger) : IRetrievalService
{
    private const int ChannelLimit = 60;
    private Dictionary<Guid, string>? _repoNames;

    internal async Task<Dictionary<Guid, string>> RepoNamesAsync(Guid workspaceId, CancellationToken ct) =>
        _repoNames ??= await db.Repositories.AsNoTracking().Where(r => r.WorkspaceId == workspaceId).ToDictionaryAsync(r => r.Id, r => r.Name, ct);

    // ------------------------------------------------------------------ code

    public async Task<IReadOnlyList<CodeHitDto>> SearchCodeAsync(SearchScope scope, CodeSearchRequest request, CancellationToken ct = default)
    {
        var limit = Math.Clamp(request.Limit, 1, 100);
        var qa = QueryAnalysis.Analyze(request.Query);
        if (qa.Keywords.Count == 0 && qa.Identifiers.Count == 0) return [];
        var repos = Sql.EffectiveRepositories(scope);
        if (repos is { Length: 0 }) return [];

        const string filters = " AND (@repos::uuid[] IS NULL OR s.repository_id = ANY(@repos)) AND (@kinds::int[] IS NULL OR s.kind = ANY(@kinds)) AND (@langs::text[] IS NULL OR s.language = ANY(@langs))";
        IEnumerable<NpgsqlParameter> P(params NpgsqlParameter[] extra) =>
        [
            new("ws", scope.WorkspaceId), Sql.Uuids("repos", repos),
            Sql.Ints("kinds", request.Kinds is { Count: > 0 } k ? k.Select(x => (int)x) : null),
            Sql.Texts("langs", request.Languages is { Count: > 0 } l ? l.Select(x => x.ToLowerInvariant()) : null),
            new("n", ChannelLimit), .. extra,
        ];

        var fts = qa.Keywords.Count == 0 ? [] : await Sql.ScoredAsync(dataSource,
            "WITH q AS (SELECT websearch_to_tsquery('english', @q) AS w, (to_tsquery('simple', @orp) || to_tsquery('english', @or)) AS o, " +
            "ARRAY(SELECT t FROM (SELECT plainto_tsquery('english', kw) AS t FROM unnest(@kws::text[]) kw) x WHERE numnode(t) > 0) AS terms) " +
            "SELECT s.id, GREATEST(ts_rank_cd(s.search_vector, q.w, 33) * 1.5, ts_rank_cd(s.search_vector, q.o, 33))" +
            " * (0.3 + 0.7 * power(COALESCE((SELECT count(*) FILTER (WHERE s.search_vector @@ tq)::float8 / NULLIF(cardinality(q.terms), 0)" +
            " FROM unnest(q.terms) tq), 0), 2)) AS r " +
            "FROM code_symbols s, q WHERE s.workspace_id = @ws AND (s.search_vector @@ q.w OR s.search_vector @@ q.o)" + filters +
            " ORDER BY r DESC LIMIT @n",
            P(new("q", qa.Text), new("orp", qa.OrTsQuery(true)), new("or", qa.OrTsQuery(false)), Sql.Texts("kws", qa.Keywords)), ct);

        var ids = IdentifierTokens(qa);
        var ident = ids.Count == 0 ? [] : await Sql.ScoredAsync(dataSource,
            "SELECT s.id, MAX(CASE " +
            " WHEN lower(s.name) = i.t THEN 1.0" +
            " WHEN lower(s.fully_qualified_name) = i.t OR lower(s.file_path) = i.t THEN 0.97" +
            " WHEN right(lower(s.fully_qualified_name), length(i.t) + 1) = '.' || i.t THEN 0.9" +
            " WHEN strpos(lower(coalesce(s.metadata->>'route', '')), i.t) > 0 THEN 0.8" +
            " WHEN strpos(lower(s.name), i.t) > 0 THEN 0.5 + 0.4 * similarity(s.name, i.t)" +
            " WHEN strpos(lower(s.file_path), i.t) > 0 THEN 0.5 + 0.3 * similarity(s.name, i.t)" +
            " WHEN strpos(lower(s.fully_qualified_name), i.t) > 0 THEN 0.45" +
            " ELSE similarity(s.name, i.t) * 0.8 END) AS r " +
            "FROM code_symbols s JOIN unnest(@ids::text[]) AS i(t) ON (s.name % i.t OR strpos(lower(s.name), i.t) > 0 OR strpos(lower(s.fully_qualified_name), i.t) > 0 " +
            " OR strpos(lower(s.file_path), i.t) > 0 OR strpos(lower(coalesce(s.metadata->>'route', '')), i.t) > 0) " +
            "WHERE s.workspace_id = @ws" + filters + " GROUP BY s.id ORDER BY r DESC LIMIT @n",
            P(Sql.Texts("ids", ids)), ct);

        var semantic = await SemanticAsync("code_symbols", "s", scope.WorkspaceId, request.Query, filters, P, ct);

        var channels = new List<RankingMath.Channel>
        {
            new("fulltext", fts.Select(x => x.Id).ToList(), 1.0, Counted: qa.Keywords.Count > 0),
            new("identifier", ident.Select(x => x.Id).ToList(), 1.3, Counted: ids.Count > 0),
            new("semantic", semantic.Select(x => x.Id).ToList(), 1.0, Counted: false),
        };
        var fused = RankingMath.Rrf(channels);
        if (fused.Count == 0) return [];
        var maxRrf = RankingMath.MaxRrf(channels);
        var strength = Strengths(fts, ident, semantic);

        var prelim = fused.Select(kv => (Id: kv.Key, Score: RankingMath.Blend(kv.Value.Rrf, maxRrf, strength.GetValueOrDefault(kv.Key)), kv.Value.Reasons))
            .OrderByDescending(x => x.Score).Take(limit * 3).ToList();
        var pids = prelim.Select(p => p.Id).ToList();
        var symbols = await db.CodeSymbols.AsNoTracking().Where(s => pids.Contains(s.Id) && s.WorkspaceId == scope.WorkspaceId).ToDictionaryAsync(s => s.Id, ct);
        var names = await RepoNamesAsync(scope.WorkspaceId, ct);

        var perFile = new Dictionary<string, int>(StringComparer.Ordinal);
        var hits = new List<CodeHitDto>();
        foreach (var p in prelim)
        {
            if (!symbols.TryGetValue(p.Id, out var s)) continue;
            var ageDays = (DateTimeOffset.UtcNow - s.IndexedAt).TotalDays;
            var score = RankingMath.Final(p.Score, RankingMath.SymbolKindFactor(s.Kind) * (0.95 + 0.05 * RankingMath.Freshness(ageDays) / 1.0));
            var fileKey = s.RepositoryId + ":" + s.FilePath;
            score = Math.Round(score * RankingMath.DiversityPenalty(perFile.GetValueOrDefault(fileKey)), 4);
            perFile[fileKey] = perFile.GetValueOrDefault(fileKey) + 1;
            hits.Add(ToHit(s, names, score, p.Reasons, qa));
        }
        return hits.OrderByDescending(h => h.Score).Take(limit).ToList();
    }

    internal CodeHitDto ToHit(CodeSymbol s, IReadOnlyDictionary<Guid, string> names, double score, IEnumerable<string> reasons, QueryAnalysis? qa)
    {
        var snippet = sanitizer.SanitizeForAgent(Snippets.Trim(s.Content, qa?.Keywords ?? [], 25), out _);
        var summary = s.Summary is null ? null : sanitizer.SanitizeForAgent(s.Summary, out _);
        return new CodeHitDto(s.Id, s.RepositoryId, names.GetValueOrDefault(s.RepositoryId, "?"), s.FilePath, s.Kind, s.Name, s.FullyQualifiedName,
            s.Signature, s.StartLine, s.EndLine, snippet, summary, score, s.CommitSha, reasons.ToList());
    }

    // ------------------------------------------------------------------ knowledge

    public Task<IReadOnlyList<KnowledgeHitDto>> SearchKnowledgeAsync(SearchScope scope, KnowledgeSearchRequest request, CancellationToken ct = default) =>
        SearchKnowledgeCoreAsync(scope, request, null, ct);

    internal async Task<IReadOnlyList<KnowledgeHitDto>> SearchKnowledgeCoreAsync(SearchScope scope, KnowledgeSearchRequest request, IReadOnlyList<KnowledgeStatus>? statusesOverride, CancellationToken ct)
    {
        var limit = Math.Clamp(request.Limit, 1, 100);
        var qa = QueryAnalysis.Analyze(request.Query);
        if (qa.Keywords.Count == 0 && qa.Identifiers.Count == 0) return [];
        var repos = Sql.EffectiveRepositories(scope);
        var statuses = statusesOverride?.ToList() ?? DefaultStatuses(request);

        const string filters = " AND k.status = ANY(@statuses) AND (@types::int[] IS NULL OR k.type = ANY(@types))" +
                               " AND (k.repository_id IS NULL OR @repos::uuid[] IS NULL OR k.repository_id = ANY(@repos))" +
                               " AND (@unverified OR k.verification = 1)";
        IEnumerable<NpgsqlParameter> P(params NpgsqlParameter[] extra) =>
        [
            new("ws", scope.WorkspaceId), Sql.Uuids("repos", repos), Sql.Ints("statuses", statuses.Select(s => (int)s)),
            Sql.Ints("types", request.Types is { Count: > 0 } t ? t.Select(x => (int)x) : null),
            new("unverified", request.IncludeUnverified), new("n", ChannelLimit), .. extra,
        ];

        var fts = qa.Keywords.Count == 0 ? [] : await Sql.ScoredAsync(dataSource,
            "WITH q AS (SELECT websearch_to_tsquery('english', @q) AS w, (to_tsquery('simple', @orp) || to_tsquery('english', @or)) AS o, " +
            "ARRAY(SELECT t FROM (SELECT plainto_tsquery('english', kw) AS t FROM unnest(@kws::text[]) kw) x WHERE numnode(t) > 0) AS terms) " +
            "SELECT k.id, GREATEST(ts_rank_cd(k.search_vector, q.w, 33) * 1.5, ts_rank_cd(k.search_vector, q.o, 33))" +
            // Query-term coverage: an entry answering the WHOLE question beats a long one repeating a single term.
            " * (0.3 + 0.7 * power(COALESCE((SELECT count(*) FILTER (WHERE k.search_vector @@ tq)::float8 / NULLIF(cardinality(q.terms), 0)" +
            " FROM unnest(q.terms) tq), 0), 2)) AS r " +
            "FROM knowledge_entries k, q WHERE k.workspace_id = @ws AND (k.search_vector @@ q.w OR k.search_vector @@ q.o)" + filters +
            " ORDER BY r DESC LIMIT @n",
            P(new("q", qa.Text), new("orp", qa.OrTsQuery(true)), new("or", qa.OrTsQuery(false)), Sql.Texts("kws", qa.Keywords)), ct);

        var ids = IdentifierTokens(qa);
        var ident = ids.Count == 0 ? [] : await Sql.ScoredAsync(dataSource,
            "SELECT k.id, MAX(CASE WHEN lower(k.title) = i.t THEN 1.0 WHEN strpos(lower(k.title), i.t) > 0 THEN 0.85" +
            " WHEN i.t = ANY(SELECT lower(x) FROM unnest(k.tags) x) THEN 0.8 WHEN strpos(lower(k.content), i.t) > 0 THEN 0.6 ELSE 0 END) AS r " +
            "FROM knowledge_entries k JOIN unnest(@ids::text[]) AS i(t) ON (strpos(lower(k.title), i.t) > 0 OR strpos(lower(k.content), i.t) > 0" +
            " OR i.t = ANY(SELECT lower(x) FROM unnest(k.tags) x)) WHERE k.workspace_id = @ws" + filters +
            " GROUP BY k.id ORDER BY r DESC LIMIT @n",
            P(Sql.Texts("ids", ids)), ct);

        var tags = qa.Keywords.Count == 0 ? [] : await Sql.ScoredAsync(dataSource,
            "SELECT k.id, COUNT(*)::float8 AS r FROM knowledge_entries k, unnest(k.tags) tg WHERE k.workspace_id = @ws AND lower(tg) = ANY(@kw)" + filters +
            " GROUP BY k.id ORDER BY r DESC LIMIT @n",
            P(Sql.Texts("kw", qa.Keywords.Concat(ids).Distinct())), ct);

        var semantic = await SemanticAsync("knowledge_entries", "k", scope.WorkspaceId, request.Query, filters, P, ct);

        var channels = new List<RankingMath.Channel>
        {
            new("fulltext", fts.Select(x => x.Id).ToList(), 1.0, Counted: qa.Keywords.Count > 0),
            new("identifier", ident.Select(x => x.Id).ToList(), 1.2, Counted: ids.Count > 0),
            new("semantic", semantic.Select(x => x.Id).ToList(), 1.0, Counted: false),
            new("tags", tags.Select(x => x.Id).ToList(), 0.5, Counted: false),
        };
        var fused = RankingMath.Rrf(channels);
        if (fused.Count == 0) return [];
        var maxRrf = RankingMath.MaxRrf(channels);
        var strength = Strengths(fts, ident, semantic);
        foreach (var (id, s) in tags) strength[id] = Math.Max(strength.GetValueOrDefault(id), Math.Min(0.6, 0.3 * s));

        var prelim = fused.Select(kv => (Id: kv.Key, Score: RankingMath.Blend(kv.Value.Rrf, maxRrf, strength.GetValueOrDefault(kv.Key)), kv.Value.Reasons))
            .OrderByDescending(x => x.Score).Take(limit * 3).ToList();
        var pids = prelim.Select(p => p.Id).ToList();
        var entries = await db.KnowledgeEntries.AsNoTracking().Include(e => e.Evidence)
            .Where(e => pids.Contains(e.Id) && e.WorkspaceId == scope.WorkspaceId).ToDictionaryAsync(e => e.Id, ct);
        var names = await RepoNamesAsync(scope.WorkspaceId, ct);

        var hits = new List<KnowledgeHitDto>();
        foreach (var p in prelim)
        {
            if (!entries.TryGetValue(p.Id, out var e)) continue;
            var score = RankingMath.Final(p.Score, Multiplier(e));
            hits.Add(new KnowledgeHitDto(KnowledgeMapper.ToSummary(e, names, sanitizer), score, p.Reasons.ToList()));
        }
        return hits.OrderByDescending(h => h.Score).Take(limit).ToList();
    }

    internal static double Multiplier(KnowledgeEntry e)
    {
        var age = (DateTimeOffset.UtcNow - (e.LastValidatedAt is { } v && v > e.UpdatedAt ? v : e.UpdatedAt)).TotalDays;
        return RankingMath.KnowledgeMultiplier(e.RankBoost, e.Verification, e.Origin, e.Status, e.Confidence, age);
    }

    internal static List<KnowledgeStatus> DefaultStatuses(KnowledgeSearchRequest r)
    {
        var s = new List<KnowledgeStatus> { KnowledgeStatus.Active, KnowledgeStatus.NeedsReview };
        if (r.IncludeProposed) s.Add(KnowledgeStatus.Proposed);
        if (r.IncludeOutdated) s.Add(KnowledgeStatus.Outdated);
        return s;
    }

    // ------------------------------------------------------------------ shared

    private static List<string> IdentifierTokens(QueryAnalysis qa)
    {
        var list = qa.Identifiers.Select(i => i.ToLowerInvariant()).ToList();
        foreach (var (_, route) in qa.Endpoints) list.Add(route.ToLowerInvariant());
        foreach (var p in qa.Paths) list.Add(p.ToLowerInvariant());
        return list.Where(t => t.Length >= 3).Distinct().Take(20).ToList();
    }

    private static Dictionary<Guid, double> Strengths(List<(Guid Id, double Score)> fts, List<(Guid Id, double Score)> ident, List<(Guid Id, double Score)> semantic)
    {
        var d = new Dictionary<Guid, double>();
        void Max(Guid id, double v) => d[id] = Math.Max(d.GetValueOrDefault(id), v);
        foreach (var (id, r) in fts) Max(id, RankingMath.FullTextStrength(r));
        foreach (var (id, r) in ident) Max(id, Math.Clamp(r, 0, 1));
        foreach (var (id, r) in semantic) Max(id, RankingMath.SemanticStrength(r));
        return d;
    }

    /// <summary>Vector kNN. Query vectors are produced with containsSourceCode=true so they use the same model as stored code/knowledge vectors.</summary>
    private async Task<List<(Guid Id, double Score)>> SemanticAsync(string table, string alias, Guid workspaceId, string query,
        string filters, Func<NpgsqlParameter[], IEnumerable<NpgsqlParameter>> parameters, CancellationToken ct)
    {
        try
        {
            var emb = await embeddings.EmbedAsync([query], workspaceId, containsSourceCode: true, ct);
            if (emb.Vectors.Count == 0) return [];
            var v = emb.Vectors[0];
            return await Sql.ScoredAsync(dataSource,
                $"SELECT {alias}.id, 1 - ({alias}.embedding <=> @v) AS r FROM {table} {alias} " +
                $"WHERE {alias}.workspace_id = @ws AND {alias}.embedding IS NOT NULL AND {alias}.embedding_model = @model AND vector_dims({alias}.embedding) = @dims" +
                filters + $" ORDER BY {alias}.embedding <=> @v LIMIT @n",
                parameters([Sql.Vec("v", v), new("model", emb.Model), new("dims", v.Length)]), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Semantic channel unavailable; continuing with lexical retrieval only.");
            return [];
        }
    }
}

/// <summary>Picks the most relevant window of a code unit (signature first, then the densest keyword window).</summary>
public static class Snippets
{
    public static string Trim(string? content, IReadOnlyList<string> keywords, int maxLines = 25)
    {
        if (string.IsNullOrEmpty(content)) return "";
        var lines = content.Replace("\r\n", "\n").Split('\n');
        if (lines.Length <= maxLines) return Clip(content);
        var kws = keywords.Where(k => k.Length >= 3).Select(k => k.ToLowerInvariant()).ToArray();
        var scores = lines.Select(l => { var low = l.ToLowerInvariant(); return kws.Count(k => low.Contains(k, StringComparison.Ordinal)); }).ToArray();
        var bestStart = 0; var best = -1;
        var window = maxLines - 2;
        var sum = scores.Take(window).Sum();
        for (var start = 0; start + window <= lines.Length; start++)
        {
            if (start > 0) sum += scores[start + window - 1] - scores[start - 1];
            if (sum > best) { best = sum; bestStart = start; }
        }
        if (best <= 0) bestStart = 0;
        IEnumerable<string> picked;
        if (bestStart <= 1) picked = lines.Take(maxLines).Append("…");
        else picked = new[] { lines[0], "…" }.Concat(lines.Skip(bestStart).Take(window)).Append("…");
        return Clip(string.Join('\n', picked));
    }

    private static string Clip(string s) => s.Length > 4000 ? s[..4000] + "\n…" : s;
}
