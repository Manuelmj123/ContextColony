using System.Text.RegularExpressions;
using ContextColony.Application.Abstractions;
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
/// Consolidate → Reevaluate: the scheduled maintenance that keeps collective memory healthy as it grows.
/// <list type="bullet">
/// <item><b>Duplicates</b> — exact (content hash) and near (same type, cosine ≥ 0.95) duplicates are merged into the
/// most trusted entry; evidence and usage signals move along, a resolved Duplicate conflict documents it.</item>
/// <item><b>Contradictions</b> — highly similar entries whose key facts differ (numbers, negations, antonyms) open a
/// Contradiction conflict for humans. Never auto-resolved: picking the "true" fact needs judgement.</item>
/// <item><b>Staleness</b> — entries without verified evidence that nobody retrieved for 90 days → NeedsReview.</item>
/// <item><b>Re-evaluation</b> — evidence whose file content hash changed is re-checked (excerpt still there?);
/// deleted files unverify evidence and can make knowledge Outdated.</item>
/// <item><b>Learning</b> — rank boosts recomputed from feedback/usage; knowledge gaps clustered and closed when answered.</item>
/// <item><b>Retention</b> — rejected/merged knowledge, telemetry and AI cache purged per workspace settings.</item>
/// </list>
/// </summary>
public sealed partial class ConsolidationService(
    ColonyDbContext db, NpgsqlDataSource dataSource, KnowledgeWriter writer, RetrievalService retrieval, ILogger<ConsolidationService> logger) : IConsolidationService
{
    public const double MergeCosine = 0.95;
    public const double ContradictionCosine = 0.85;
    public const int StaleDays = 90;
    private const string Actor = "consolidation";

    public async Task<ConsolidationResultDto> ConsolidateAsync(Guid workspaceId, CancellationToken ct = default)
    {
        var ws = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workspaceId, ct) ?? throw new KeyNotFoundException("Workspace not found.");
        var notes = new List<string>();
        var merged = 0; var conflicts = 0; var stale = 0;
        var mergedIds = new HashSet<Guid>();
        var changed = new List<KnowledgeEntry>();

        // ---- 1. exact duplicates (same normalized content, same repository scope)
        var exactGroups = await db.KnowledgeEntries.AsNoTracking()
            .Where(e => e.WorkspaceId == workspaceId && (e.Status == KnowledgeStatus.Active || e.Status == KnowledgeStatus.NeedsReview || e.Status == KnowledgeStatus.Proposed))
            .GroupBy(e => new { e.ContentHash, e.RepositoryId }).Where(g => g.Count() > 1).Select(g => g.Key.ContentHash).Take(200).ToListAsync(ct);
        foreach (var hash in exactGroups)
        {
            var group = await db.KnowledgeEntries.Include(e => e.Evidence)
                .Where(e => e.WorkspaceId == workspaceId && e.ContentHash == hash && (e.Status == KnowledgeStatus.Active || e.Status == KnowledgeStatus.NeedsReview || e.Status == KnowledgeStatus.Proposed))
                .ToListAsync(ct);
            foreach (var byRepo in group.GroupBy(e => e.RepositoryId).Where(g => g.Count() > 1))
            {
                var ordered = byRepo.OrderByDescending(Trust).ThenBy(e => e.CreatedAt).ToList();
                foreach (var loser in ordered.Skip(1))
                {
                    MergeWithRecord(ordered[0], loser, "exact duplicate");
                    mergedIds.Add(loser.Id); merged++;
                    changed.Add(ordered[0]);
                }
            }
        }

        // ---- 2. near duplicates & contradiction candidates (pairs touching recently changed entries)
        var since = DateTimeOffset.UtcNow.AddDays(-14);
        var models = await db.KnowledgeEntries.AsNoTracking()
            .Where(e => e.WorkspaceId == workspaceId && e.EmbeddingModel != null && e.Status != KnowledgeStatus.Merged && e.Status != KnowledgeStatus.Rejected)
            .GroupBy(e => e.EmbeddingModel!).Select(g => g.Key).ToListAsync(ct);
        foreach (var model in models)
        {
            var pairs = await SimilarPairsAsync(workspaceId, model, since, ct);
            foreach (var (a, b, sim) in pairs)
            {
                if (mergedIds.Contains(a) || mergedIds.Contains(b)) continue;
                var ea = await db.KnowledgeEntries.Include(e => e.Evidence).FirstAsync(e => e.Id == a, ct);
                var eb = await db.KnowledgeEntries.Include(e => e.Evidence).FirstAsync(e => e.Id == b, ct);
                if (ea.RepositoryId is not null && eb.RepositoryId is not null && ea.RepositoryId != eb.RepositoryId) continue;
                if (IsDeterministic(ea) && IsDeterministic(eb)) continue; // owned by extraction; their sources differ
                if (LooksContradictory(ea.Content, eb.Content))
                {
                    if (await OpenConflictExistsAsync(workspaceId, a, b, ct)) continue;
                    var (first, second) = Trust(ea) >= Trust(eb) ? (eb, ea) : (ea, eb);
                    db.KnowledgeConflicts.Add(new KnowledgeConflict
                    {
                        WorkspaceId = workspaceId, KnowledgeEntryId = first.Id, OtherEntryId = second.Id, Kind = ConflictKind.Contradiction,
                        Description = $"Automatically detected: entries are {sim:P0} similar but state different facts (numbers, negations or opposite terms). Please review which is correct.",
                        ReportedBy = Actor, ReportedByType = ActorType.System,
                    });
                    conflicts++;
                    notes.Add($"Possible contradiction: \"{Short(first.Title)}\" vs \"{Short(second.Title)}\"");
                }
                else if (sim >= MergeCosine)
                {
                    var (keeper, loser) = Trust(ea) >= Trust(eb) ? (ea, eb) : (eb, ea);
                    MergeWithRecord(keeper, loser, $"near duplicate ({sim:P0} similar)");
                    mergedIds.Add(loser.Id); merged++;
                    changed.Add(keeper);
                }
            }
        }
        if (merged > 0) notes.Add($"Merged {merged} duplicate entr{(merged == 1 ? "y" : "ies")}.");

        // ---- 3. stale knowledge: no verified evidence and not used for a long time
        var staleCut = DateTimeOffset.UtcNow.AddDays(-StaleDays);
        var staleEntries = await db.KnowledgeEntries
            .Where(e => e.WorkspaceId == workspaceId && e.Status == KnowledgeStatus.Active && e.Origin != KnowledgeOrigin.Extracted
                        && e.UpdatedAt < staleCut && (e.LastValidatedAt == null || e.LastValidatedAt < staleCut)
                        && (e.LastRetrievedAt == null || e.LastRetrievedAt < staleCut) && !e.Evidence.Any(ev => ev.Verified))
            .Take(500).ToListAsync(ct);
        foreach (var e in staleEntries)
        {
            e.Status = KnowledgeStatus.NeedsReview;
            e.UpdatedAt = DateTimeOffset.UtcNow;
            writer.AddRevision(e, Actor, $"needs review: no verified evidence and unused for {StaleDays} days");
            stale++;
        }
        if (stale > 0) notes.Add($"Flagged {stale} stale entr{(stale == 1 ? "y" : "ies")} for review.");

        await writer.EmbedAsync(changed.Distinct().ToList(), ct);
        await db.SaveChangesAsync(ct);

        // ---- 4. re-evaluate evidence against the current index
        var reverified = await ReevaluateAsync(workspaceId, null, ct);

        // ---- 5. learned rank boosts (same formula as RankingMath.RankBoost)
        int rankUpdated;
        await using (var cmd = dataSource.CreateCommand(
            "WITH c AS (SELECT id, ROUND(LEAST(1.5, GREATEST(0.5, LEAST(1.5, GREATEST(0.5, 2.0 * (useful_count + 1)::float8 / (useful_count + not_useful_count + 2))) " +
            "  + LEAST(0.1, log(1 + GREATEST(retrieval_count, 0)) * 0.03)))::numeric, 4)::float8 AS b FROM knowledge_entries WHERE workspace_id = @ws) " +
            "UPDATE knowledge_entries k SET rank_boost = c.b FROM c WHERE k.id = c.id AND abs(k.rank_boost - c.b) > 0.0001"))
        {
            cmd.Parameters.AddWithValue("ws", workspaceId);
            rankUpdated = await cmd.ExecuteNonQueryAsync(ct);
        }

        // ---- 6. gaps: cluster similar questions, close the ones now answered
        var gapsOpen = await ConsolidateGapsAsync(workspaceId, notes, ct);

        // ---- 7. retention
        await RetentionAsync(workspaceId, ws.Settings, notes, ct);

        if (conflicts > 0 || merged > 0) await writer.SafePublish(workspaceId, ColonyEvents.ConflictChanged, new { action = "consolidated", conflicts, merged }, ct);
        await writer.SafePublish(workspaceId, ColonyEvents.KnowledgeChanged, new { action = "consolidated", merged, conflicts, stale, reverified, rankUpdated }, ct);
        logger.LogInformation("Consolidation {Workspace}: merged={Merged} conflicts={Conflicts} stale={Stale} reevaluated={Re} rank={Rank} gaps={Gaps}",
            workspaceId, merged, conflicts, stale, reverified, rankUpdated, gapsOpen);
        return new ConsolidationResultDto(merged, conflicts, stale, reverified, rankUpdated, gapsOpen, notes);
    }

    private void MergeWithRecord(KnowledgeEntry keeper, KnowledgeEntry loser, string reason)
    {
        writer.Merge(keeper, loser, Actor, reason);
        db.KnowledgeConflicts.Add(new KnowledgeConflict
        {
            WorkspaceId = keeper.WorkspaceId, KnowledgeEntryId = keeper.Id, OtherEntryId = loser.Id, Kind = ConflictKind.Duplicate,
            Status = ConflictStatus.Resolved, Description = $"Duplicate detected automatically ({reason}).", ReportedBy = Actor, ReportedByType = ActorType.System,
            Resolution = $"merge: merged \"{Short(loser.Title)}\" into the more trusted entry", ResolvedBy = Actor, ResolvedAt = DateTimeOffset.UtcNow,
        });
    }

    private static bool IsDeterministic(KnowledgeEntry e) => e.Origin == KnowledgeOrigin.Extracted && e.SourceKey is not null && !e.SourceKey.StartsWith("commit:", StringComparison.Ordinal);

    /// <summary>Trust ordering for choosing which duplicate survives (verified, human/extracted, active, useful).</summary>
    public static double Trust(KnowledgeEntry e) =>
        (e.Verification switch { VerificationStatus.Verified => 4, VerificationStatus.Disputed => 0, _ => 2 }) +
        (e.Origin switch { KnowledgeOrigin.HumanAuthored => 3, KnowledgeOrigin.Extracted => 2.5, KnowledgeOrigin.AgentContributed => 1, _ => 0.5 }) +
        (e.Status == KnowledgeStatus.Active ? 1 : 0) + Math.Min(1, (e.UsefulCount - e.NotUsefulCount) * 0.05) + e.Confidence * 0.5;

    private async Task<List<(Guid A, Guid B, double Sim)>> SimilarPairsAsync(Guid ws, string model, DateTimeOffset since, CancellationToken ct)
    {
        // MATERIALIZED forces the model/dimension filter to run before any distance is computed
        // (pgvector raises an error when comparing vectors of different dimensions).
        await using var cmd = dataSource.CreateCommand(
            "WITH c AS MATERIALIZED (SELECT id, type, embedding, updated_at FROM knowledge_entries WHERE workspace_id = @ws AND status IN (0, 1, 2) " +
            "  AND embedding IS NOT NULL AND embedding_model = @model AND vector_dims(embedding) = (SELECT vector_dims(embedding) FROM knowledge_entries " +
            "  WHERE workspace_id = @ws AND embedding_model = @model AND embedding IS NOT NULL LIMIT 1)), " +
            "r AS MATERIALIZED (SELECT * FROM c WHERE updated_at >= @since ORDER BY updated_at DESC LIMIT 500) " +
            "SELECT r.id, o.id, 1 - (r.embedding <=> o.embedding) AS sim FROM r JOIN c o ON o.type = r.type AND o.id <> r.id " +
            "WHERE (r.embedding <=> o.embedding) <= @maxd ORDER BY sim DESC LIMIT 400");
        cmd.Parameters.AddWithValue("ws", ws);
        cmd.Parameters.AddWithValue("model", model);
        cmd.Parameters.AddWithValue("since", since);
        cmd.Parameters.AddWithValue("maxd", 1 - ContradictionCosine);
        var seen = new HashSet<(Guid, Guid)>();
        var list = new List<(Guid, Guid, double)>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var (a, b) = (rd.GetGuid(0), rd.GetGuid(1));
            var key = a.CompareTo(b) < 0 ? (a, b) : (b, a);
            if (seen.Add(key)) list.Add((key.Item1, key.Item2, rd.GetDouble(2)));
        }
        return list;
    }

    private Task<bool> OpenConflictExistsAsync(Guid ws, Guid a, Guid b, CancellationToken ct) =>
        db.KnowledgeConflicts.AnyAsync(c => c.WorkspaceId == ws && c.Kind == ConflictKind.Contradiction && c.Status != ConflictStatus.Resolved &&
                                            ((c.KnowledgeEntryId == a && c.OtherEntryId == b) || (c.KnowledgeEntryId == b && c.OtherEntryId == a)), ct);

    [GeneratedRegex(@"\b\d+(?:[.,]\d+)?\s*(?:ms|s|sec|seconds?|min|minutes?|h|hours?|days?|%|kb|mb|gb|tb|rps|req|requests?|retries|times|x|items|rows)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex Number();

    [GeneratedRegex(@"\b(not|never|no longer|don't|doesn't|do not|does not|must not|mustn't|shouldn't|should not|cannot|can't|won't|isn't|aren't|without)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Negation();

    private static readonly (string A, string B)[] Antonyms =
    [
        ("enabled", "disabled"), ("sync", "async"), ("synchronous", "asynchronous"), ("allowed", "forbidden"), ("required", "optional"),
        ("true", "false"), ("always", "never"), ("increase", "decrease"), ("before", "after"), ("public", "private"), ("deprecated", "recommended"),
        ("mutable", "immutable"), ("blocking", "non-blocking"), ("inclusive", "exclusive"), ("ascending", "descending"),
    ];

    /// <summary>Heuristic "do these two similar texts state different facts?" (numbers, negation polarity, antonyms).</summary>
    public static bool LooksContradictory(string a, string b)
    {
        static HashSet<string> Nums(string s) => Number().Matches(s).Select(m => Regex.Replace(m.Value.ToLowerInvariant(), @"\s+", "")).ToHashSet();
        var na = Nums(a); var nb = Nums(b);
        if (na.Count > 0 && nb.Count > 0 && !na.SetEquals(nb) && na.Count + nb.Count <= 12) return true;
        var negA = Negation().IsMatch(a); var negB = Negation().IsMatch(b);
        if (negA != negB) return true;
        var la = a.ToLowerInvariant(); var lb = b.ToLowerInvariant();
        bool Has(string s, string w) => Regex.IsMatch(s, $@"\b{Regex.Escape(w)}\b");
        foreach (var (x, y) in Antonyms)
            if ((Has(la, x) && !Has(la, y) && Has(lb, y) && !Has(lb, x)) || (Has(la, y) && !Has(la, x) && Has(lb, x) && !Has(lb, y))) return true;
        return false;
    }

    private async Task<int> ConsolidateGapsAsync(Guid ws, List<string> notes, CancellationToken ct)
    {
        var gaps = await db.KnowledgeGaps.Where(g => g.WorkspaceId == ws && g.Status == GapStatus.Open).OrderByDescending(g => g.Occurrences).Take(500).ToListAsync(ct);
        var sets = gaps.ToDictionary(g => g.Id, g => g.NormalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet());
        var removed = new HashSet<Guid>();
        for (var i = 0; i < gaps.Count; i++)
        {
            if (removed.Contains(gaps[i].Id)) continue;
            for (var j = i + 1; j < gaps.Count; j++)
            {
                if (removed.Contains(gaps[j].Id)) continue;
                var (sa, sb) = (sets[gaps[i].Id], sets[gaps[j].Id]);
                var union = sa.Union(sb).Count();
                if (union == 0 || (double)sa.Intersect(sb).Count() / union < 0.6) continue;
                gaps[i].Occurrences += gaps[j].Occurrences;
                gaps[i].BestScore = Math.Max(gaps[i].BestScore, gaps[j].BestScore);
                if (gaps[j].LastSeenAt > gaps[i].LastSeenAt) gaps[i].LastSeenAt = gaps[j].LastSeenAt;
                if (gaps[j].FirstSeenAt < gaps[i].FirstSeenAt) gaps[i].FirstSeenAt = gaps[j].FirstSeenAt;
                db.KnowledgeGaps.Remove(gaps[j]);
                removed.Add(gaps[j].Id);
            }
        }
        var addressed = 0;
        foreach (var g in gaps.Where(g => !removed.Contains(g.Id)).Take(30))
        {
            var hits = await retrieval.SearchKnowledgeAsync(new SearchScope(ws), new KnowledgeSearchRequest(g.Query, 1), ct);
            if (hits.Count > 0 && hits[0].Score >= 0.5)
            {
                g.Status = GapStatus.Addressed;
                g.BestScore = hits[0].Score;
                addressed++;
            }
        }
        await db.SaveChangesAsync(ct);
        if (removed.Count > 0) notes.Add($"Clustered {removed.Count} similar knowledge gap(s).");
        if (addressed > 0) notes.Add($"{addressed} knowledge gap(s) are now answered by existing knowledge.");
        return gaps.Count - removed.Count - addressed;
    }

    private async Task RetentionAsync(Guid ws, WorkspaceSettings settings, List<string> notes, CancellationToken ct)
    {
        async Task<int> Exec(string sql, params (string Name, object Value)[] ps)
        {
            await using var cmd = dataSource.CreateCommand(sql);
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
            return await cmd.ExecuteNonQueryAsync(ct);
        }
        if (settings.RejectedKnowledgeRetentionDays > 0)
        {
            var cut = DateTimeOffset.UtcNow.AddDays(-settings.RejectedKnowledgeRetentionDays);
            var n = await Exec("DELETE FROM knowledge_entries WHERE workspace_id = @ws AND status IN (4, 6) AND updated_at < @cut", ("ws", ws), ("cut", cut));
            if (n > 0) notes.Add($"Purged {n} rejected/merged entr{(n == 1 ? "y" : "ies")} past retention.");
        }
        if (settings.TelemetryRetentionDays > 0)
        {
            var cut = DateTimeOffset.UtcNow.AddDays(-settings.TelemetryRetentionDays);
            var n = await Exec("DELETE FROM tool_invocations WHERE workspace_id = @ws AND created_at < @cut", ("ws", ws), ("cut", cut));
            n += await Exec("DELETE FROM ai_usage WHERE workspace_id = @ws AND created_at < @cut", ("ws", ws), ("cut", cut));
            if (n > 0) notes.Add($"Purged {n} telemetry record(s) past retention.");
        }
        await Exec("DELETE FROM ai_cache WHERE created_at < @cut", ("cut", DateTimeOffset.UtcNow.AddDays(-30)));
    }

    // ================================================================== re-evaluation

    public async Task<int> ReevaluateAsync(Guid workspaceId, Guid? repositoryId, CancellationToken ct = default)
    {
        var entries = await db.KnowledgeEntries.Include(e => e.Evidence)
            .Where(e => e.WorkspaceId == workspaceId && (e.Status == KnowledgeStatus.Active || e.Status == KnowledgeStatus.NeedsReview || e.Status == KnowledgeStatus.Proposed)
                        && e.Evidence.Any(ev => ev.FilePath != null && ev.RepositoryId != null && (repositoryId == null || ev.RepositoryId == repositoryId)))
            .Take(3000).ToListAsync(ct);
        if (entries.Count == 0) return 0;
        var repoIds = entries.SelectMany(e => e.Evidence).Where(ev => ev.RepositoryId != null).Select(ev => ev.RepositoryId!.Value).Distinct().ToList();
        var files = (await db.SourceFiles.AsNoTracking().Where(f => f.WorkspaceId == workspaceId && repoIds.Contains(f.RepositoryId))
                .Select(f => new { f.Id, f.RepositoryId, f.Path, f.ContentHash, f.CommitSha, f.LineCount }).ToListAsync(ct))
            .ToDictionary(f => (f.RepositoryId, f.Path));

        var touched = 0;
        var statusChanged = new List<KnowledgeEntry>();
        foreach (var e in entries)
        {
            bool deleted = false, broken = false, refreshed = false;
            foreach (var ev in e.Evidence.Where(ev => ev.FilePath != null && ev.RepositoryId != null && (repositoryId == null || ev.RepositoryId == repositoryId)))
            {
                if (!files.TryGetValue((ev.RepositoryId!.Value, ev.FilePath!), out var f))
                {
                    if (ev.Verified) { ev.Verified = false; deleted = true; }
                    continue;
                }
                if (ev.FileContentHash == f.ContentHash)
                {
                    if (!ev.Verified && ev.FileContentHash is not null && string.IsNullOrEmpty(ev.Excerpt)) { ev.Verified = true; refreshed = true; }
                    continue;
                }
                var still = ev.StartLine is not { } sl || sl <= f.LineCount;
                if (still && !string.IsNullOrWhiteSpace(ev.Excerpt)) still = await ExcerptStillPresentAsync(f.Id, ev.Excerpt, ct);
                if (still)
                {
                    ev.FileContentHash = f.ContentHash;
                    ev.CommitSha = f.CommitSha;
                    ev.Verified = true;
                    refreshed = true;
                }
                else if (ev.Verified) { ev.Verified = false; broken = true; }
                else ev.FileContentHash = f.ContentHash; // was already unverified: remember we checked this version
            }
            if (deleted || broken || refreshed) touched++;
            if (refreshed && !deleted && !broken) e.LastValidatedAt = DateTimeOffset.UtcNow;
            if (!(deleted || broken) || IsDeterministic(e)) continue; // extracted entries are regenerated by extraction

            var anyVerified = e.Evidence.Any(x => x.Verified);
            var before = e.Status;
            if (deleted && !anyVerified)
                e.Status = e.Origin == KnowledgeOrigin.HumanAuthored ? KnowledgeStatus.NeedsReview : KnowledgeStatus.Outdated;
            else if (e.Status == KnowledgeStatus.Active)
                e.Status = KnowledgeStatus.NeedsReview;
            if (e.Status != before)
            {
                e.UpdatedAt = DateTimeOffset.UtcNow;
                writer.AddRevision(e, Actor, deleted && !anyVerified
                    ? $"{ColonyMarkdown.StatusLabel(e.Status)}: evidence files were deleted"
                    : "needs review: the code referenced by its evidence changed");
                statusChanged.Add(e);
            }
        }
        await db.SaveChangesAsync(ct);
        foreach (var e in statusChanged.Take(50)) await writer.PublishAsync(workspaceId, e.Id, "reevaluated", e.Status, e.Title, ct);
        return touched;
    }

    private async Task<bool> ExcerptStillPresentAsync(Guid fileId, string excerpt, CancellationToken ct)
    {
        var norm = Regex.Replace(excerpt.Trim(), @"\s+", " ");
        if (norm.Length > 300) norm = norm[..300];
        if (norm.Length < 4) return true;
        await using var cmd = dataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM code_symbols WHERE file_id = @f AND strpos(regexp_replace(content, '\\s+', ' ', 'g'), @x) > 0)");
        cmd.Parameters.AddWithValue("f", fileId);
        cmd.Parameters.AddWithValue("x", norm);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    private static string Short(string s) => s.Length > 60 ? s[..60] + "…" : s;
}
