using System.Text.RegularExpressions;
using ContextColony.Application.Abstractions;
using ContextColony.Application.AI;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.AI;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pgvector;

namespace ContextColony.Infrastructure.Knowledge;

/// <summary>
/// Shared write-side primitives for knowledge entries: content hashing, immutable revisions, merging,
/// (re-)embedding and change events. Every content or status change goes through here so history is never lost.
/// </summary>
public sealed partial class KnowledgeWriter(ColonyDbContext db, IEmbeddingService embeddings, IEventPublisher events, ILogger<KnowledgeWriter> logger)
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex Ws();

    /// <summary>Hash of the normalized (case/whitespace-insensitive) type+title+content: exact-duplicate detection.</summary>
    public static string Hash(KnowledgeType type, string title, string content) =>
        AiJson.Sha256($"{(int)type}|{Ws().Replace(title.Trim().ToLowerInvariant(), " ")}|{Ws().Replace(content.Trim().ToLowerInvariant(), " ")}");

    public static List<string> NormalizeTags(IEnumerable<string>? tags) =>
        (tags ?? []).Select(t => Ws().Replace(t.Trim().ToLowerInvariant(), "-")).Where(t => t.Length is > 0 and <= 40)
            .Select(t => ContentSanitizer.StripInvisible(t, out _)).Distinct().Take(12).ToList();

    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        return p.TrimStart('/');
    }

    /// <summary>Snapshot the entry's current state as a revision (version = entry.Version).</summary>
    public void AddRevision(KnowledgeEntry e, string changedBy, string reason) =>
        db.KnowledgeRevisions.Add(new KnowledgeRevision
        {
            KnowledgeEntryId = e.Id, Version = e.Version, Title = e.Title, Content = e.Content, Status = e.Status,
            Verification = e.Verification, Confidence = e.Confidence, ChangedBy = changedBy,
            ChangeReason = reason.Length > 500 ? reason[..500] : reason,
        });

    /// <summary>Changes content → new version + revision; the old content stays in history.</summary>
    public void ApplyContent(KnowledgeEntry e, string title, string content, IReadOnlyList<string>? tags, KnowledgeType? type, string changedBy, string reason)
    {
        e.Title = title.Trim();
        e.Content = content.Trim();
        if (tags is not null) e.Tags = NormalizeTags(tags);
        if (type is { } t) e.Type = t;
        e.ContentHash = Hash(e.Type, e.Title, e.Content);
        e.Version++;
        e.UpdatedAt = DateTimeOffset.UtcNow;
        e.Embedding = null; // re-embedded by caller via EmbedAsync
        e.EmbeddingModel = null;
        AddRevision(e, changedBy, reason);
    }

    public static string EvidenceKey(KnowledgeEvidence ev) => $"{ev.RepositoryId}|{ev.FilePath}|{ev.StartLine}|{ev.Url}|{ev.CommitSha}";

    /// <summary>Adds copies of evidence rows not already present on the entry.</summary>
    public void AddEvidence(KnowledgeEntry e, IEnumerable<KnowledgeEvidence> evidence)
    {
        var known = e.Evidence.Select(EvidenceKey).ToHashSet();
        foreach (var ev in evidence)
        {
            if (!known.Add(EvidenceKey(ev))) continue;
            var copy = new KnowledgeEvidence
            {
                KnowledgeEntryId = e.Id, RepositoryId = ev.RepositoryId, FilePath = ev.FilePath, CommitSha = ev.CommitSha, StartLine = ev.StartLine,
                EndLine = ev.EndLine, SymbolId = ev.SymbolId, Excerpt = ev.Excerpt, FileContentHash = ev.FileContentHash, Url = ev.Url,
                Verified = ev.Verified, CapturedAt = ev.CapturedAt,
            };
            e.Evidence.Add(copy);
            db.KnowledgeEvidence.Add(copy);
        }
    }

    /// <summary>
    /// Consolidates <paramref name="loser"/> into <paramref name="keeper"/>: content appended (when it adds
    /// anything), tags/evidence/usage signals combined, loser marked Merged (kept for history until retention).
    /// </summary>
    public void Merge(KnowledgeEntry keeper, KnowledgeEntry loser, string changedBy, string reason)
    {
        var content = keeper.Content;
        var loserNorm = Ws().Replace(loser.Content.Trim().ToLowerInvariant(), " ");
        if (!Ws().Replace(content.ToLowerInvariant(), " ").Contains(loserNorm, StringComparison.Ordinal) && content.Length + loser.Content.Length < ContentSanitizer.MaxContentLength)
            content = content.TrimEnd() + $"\n\n---\n_Merged from {loser.Id} ({loser.Title.Trim()}):_\n" + loser.Content.Trim();
        AddEvidence(keeper, loser.Evidence);
        keeper.UsefulCount += loser.UsefulCount;
        keeper.NotUsefulCount += loser.NotUsefulCount;
        keeper.RetrievalCount += loser.RetrievalCount;
        keeper.Confidence = Math.Min(0.99, Math.Max(keeper.Confidence, loser.Confidence) + 0.02);
        keeper.RankBoost = RankingMath.RankBoost(keeper.UsefulCount, keeper.NotUsefulCount, keeper.RetrievalCount);
        keeper.RelatedRepositoryIds = keeper.RelatedRepositoryIds.Concat(loser.RelatedRepositoryIds)
            .Concat(loser.RepositoryId is { } r && r != keeper.RepositoryId ? [r] : []).Distinct().ToList();
        ApplyContent(keeper, keeper.Title, content, keeper.Tags.Concat(loser.Tags).ToList(), null, changedBy, $"merged {loser.Id}: {reason}");

        loser.Status = KnowledgeStatus.Merged;
        loser.MergedIntoId = keeper.Id;
        loser.UpdatedAt = DateTimeOffset.UtcNow;
        AddRevision(loser, changedBy, $"merged into {keeper.Id}: {reason}");
    }

    /// <summary>Restores the verification state from before a dispute (latest non-disputed revision).</summary>
    public async Task RestoreVerificationAsync(KnowledgeEntry e, CancellationToken ct)
    {
        if (e.Verification != VerificationStatus.Disputed) return;
        var prev = await db.KnowledgeRevisions.AsNoTracking().Where(r => r.KnowledgeEntryId == e.Id && r.Verification != VerificationStatus.Disputed)
            .OrderByDescending(r => r.CreatedAt).Select(r => (VerificationStatus?)r.Verification).FirstOrDefaultAsync(ct);
        e.Verification = prev ?? VerificationStatus.Unverified;
    }

    public static string EmbeddingText(KnowledgeEntry e)
    {
        var text = e.Title + "\n" + string.Join(' ', e.Tags) + "\n" + e.Content;
        return text.Length > 8000 ? text[..8000] : text;
    }

    /// <summary>
    /// Embeds entries in one batch. Knowledge is treated as containing source code (it quotes repositories), so the
    /// privacy policy applies and query vectors (also embedded as "source") always use the same model. Failures are
    /// logged and leave the embedding empty (the embed-backfill job fills gaps later) — never block a write.
    /// </summary>
    public async Task EmbedAsync(IReadOnlyList<KnowledgeEntry> entries, CancellationToken ct)
    {
        if (entries.Count == 0) return;
        try
        {
            var result = await embeddings.EmbedAsync(entries.Select(EmbeddingText).ToList(), entries[0].WorkspaceId, containsSourceCode: true, ct);
            for (var i = 0; i < entries.Count; i++)
            {
                entries[i].Embedding = new Vector(result.Vectors[i]);
                entries[i].EmbeddingModel = result.Model;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Embedding {Count} knowledge entries failed; they remain searchable lexically.", entries.Count);
        }
    }

    public Task PublishAsync(Guid workspaceId, Guid entryId, string action, KnowledgeStatus? status = null, string? title = null, CancellationToken ct = default) =>
        SafePublish(workspaceId, ColonyEvents.KnowledgeChanged, new { id = entryId, action, status = status?.ToString(), title }, ct);

    public async Task SafePublish(Guid workspaceId, string type, object payload, CancellationToken ct)
    {
        try { await events.PublishAsync(workspaceId, type, payload, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "Event publish failed"); }
    }
}
