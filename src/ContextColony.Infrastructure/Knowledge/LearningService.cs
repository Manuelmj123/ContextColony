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
/// The write side of collective memory: Validate → Store → Feedback, plus review and conflict handling.
/// <para>
/// <b>Trust model / anti-poisoning.</b> Agents can teach the colony, but an agent's statement is never a verified fact:
/// contributions are sanitized (prompt-injection, secrets, size), their evidence is checked against the index
/// (file exists in that repository → Verified evidence + content hash captured for later re-evaluation),
/// they are de-duplicated (exact hash, then embedding/title similarity → "+1 corroboration" on the existing entry),
/// and accepted according to the workspace <see cref="ReviewPolicy"/>. Agent content stays Unverified until a human
/// verifies it. Every change writes an immutable <see cref="KnowledgeRevision"/>, an audit log entry and a realtime event.
/// All queries are scoped to <c>actor.WorkspaceId</c> and the actor's repository allow-list — no cross-workspace contamination.
/// </para>
/// </summary>
public sealed class LearningService(
    ColonyDbContext db, NpgsqlDataSource dataSource, KnowledgeWriter writer, IContentSanitizer sanitizer, IAuditLogger audit,
    ILogger<LearningService> logger) : ILearningService
{
    public const double GapThreshold = TaskContextService.WeakResultThreshold;
    public const double NearDuplicateCosine = 0.92;
    public const string UpdateOfPrefix = "update-of:";

    // ================================================================== propose

    public async Task<ProposeKnowledgeResult> ProposeAsync(ActorContext actor, ProposeKnowledgeRequest request, CancellationToken ct = default)
    {
        if (!actor.CanContribute) throw new UnauthorizedAccessException("The Contribute permission is required to propose knowledge.");
        var warnings = sanitizer.ValidateContribution(request.Title, request.Content, out var rejected).ToList();
        if (rejected)
        {
            await audit.LogAsync(actor, "knowledge.propose.rejected", "knowledge", null, new { title = Clip(request.Title, 120), warnings }, ct);
            return new ProposeKnowledgeResult(Guid.Empty, KnowledgeStatus.Rejected, "Contribution rejected: " + string.Join(" ", warnings), null, warnings);
        }
        var title = ContentSanitizer.StripInvisible(request.Title.Trim(), out _);
        var content = ContentSanitizer.StripInvisible(request.Content.Trim(), out _);
        var ws = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == actor.WorkspaceId, ct) ?? throw new KeyNotFoundException("Workspace not found.");
        var repos = await db.Repositories.AsNoTracking().Where(r => r.WorkspaceId == actor.WorkspaceId).ToListAsync(ct);

        Repository? repo = null;
        if (!string.IsNullOrWhiteSpace(request.Repository))
        {
            repo = KnowledgeQueryService.Resolve(repos, request.Repository);
            if (repo is null) warnings.Add($"Repository '{Clip(request.Repository, 80)}' not found; stored as workspace-level knowledge.");
            else if (!actor.CanAccessRepository(repo.Id)) throw new UnauthorizedAccessException($"No access to repository '{repo.Name}'.");
        }
        var evidence = await ValidateEvidenceAsync(actor, repos, repo, request.Evidence, warnings, ct);
        sanitizer.SanitizeForAgent(title + "\n" + content, out var flagged);
        if (flagged) warnings.Add("Content contains instruction-like text; held for human review.");
        var confidence = Math.Clamp(request.Confidence ?? (actor.Type == ActorType.User ? 0.8 : 0.6), 0.05, actor.Type == ActorType.Agent ? 0.95 : 1.0);

        if (request.UpdatesEntryId is { } targetId)
            return await ProposeUpdateAsync(actor, ws.Settings, targetId, request, title, content, evidence, confidence, flagged, warnings, ct);

        var hash = KnowledgeWriter.Hash(request.Type, title, content);
        var dup = await db.KnowledgeEntries.Include(e => e.Evidence)
            .FirstOrDefaultAsync(e => e.WorkspaceId == actor.WorkspaceId && e.ContentHash == hash && e.Status != KnowledgeStatus.Rejected && e.Status != KnowledgeStatus.Merged && e.Status != KnowledgeStatus.Superseded, ct);
        if (dup is not null && actor.CanAccessRepository(dup.RepositoryId))
        {
            await CorroborateAsync(dup, actor, evidence, ct);
            return new ProposeKnowledgeResult(dup.Id, dup.Status, "Identical knowledge already exists; recorded your contribution as corroboration.", dup.Id, warnings);
        }

        var entry = new KnowledgeEntry
        {
            WorkspaceId = actor.WorkspaceId, RepositoryId = repo?.Id, Type = request.Type, Title = title, Content = content,
            Tags = KnowledgeWriter.NormalizeTags(request.Tags), ContentHash = hash, Confidence = confidence,
            Origin = OriginFor(actor), CreatedBy = actor.Name, CreatedByType = actor.Type, CreatedByAgentId = actor.AgentId,
            RelatedRepositoryIds = evidence.Where(e => e.RepositoryId is not null && e.RepositoryId != repo?.Id).Select(e => e.RepositoryId!.Value).Distinct().ToList(),
        };
        await writer.EmbedAsync([entry], ct);

        var near = await FindNearDuplicateAsync(entry, ct);
        if (near is not null && actor.CanAccessRepository(near.RepositoryId))
        {
            await CorroborateAsync(near, actor, evidence, ct);
            return new ProposeKnowledgeResult(near.Id, near.Status,
                $"Very similar knowledge already exists ({near.Id}: \"{Clip(near.Title, 80)}\"); recorded as corroboration. If yours adds information, propose an update with updatesEntryId.",
                near.Id, warnings);
        }

        var verified = evidence.Count(e => e.Verified);
        var (status, reason) = DecideStatus(actor, ws.Settings, verified, confidence, flagged);
        entry.Status = status;
        entry.Verification = actor.Type == ActorType.User && actor.CanReview ? VerificationStatus.Verified : VerificationStatus.Unverified;
        if (status == KnowledgeStatus.Active && actor.Type == ActorType.User) { entry.ReviewedBy = actor.Name; entry.ReviewedAt = DateTimeOffset.UtcNow; }
        if (verified > 0) entry.LastValidatedAt = DateTimeOffset.UtcNow;
        foreach (var ev in evidence) { ev.KnowledgeEntryId = entry.Id; entry.Evidence.Add(ev); }
        db.KnowledgeEntries.Add(entry);
        writer.AddRevision(entry, actor.Name, "created: " + reason);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(actor, "knowledge.propose", "knowledge", entry.Id.ToString(), new { entry.Title, type = entry.Type.ToString(), status = status.ToString(), verifiedEvidence = verified, reason }, ct);
        await writer.PublishAsync(actor.WorkspaceId, entry.Id, "created", status, entry.Title, ct);

        var msg = status == KnowledgeStatus.Active
            ? $"Accepted as active knowledge ({reason}). Id {entry.Id}."
            : $"Stored as proposed knowledge awaiting review ({reason}). Id {entry.Id}.";
        return new ProposeKnowledgeResult(entry.Id, status, msg, null, warnings.Count > 0 ? warnings : null);
    }

    public static KnowledgeOrigin OriginFor(ActorContext actor) => actor.Type switch
    {
        ActorType.User => KnowledgeOrigin.HumanAuthored,
        ActorType.System => KnowledgeOrigin.Extracted,
        _ => KnowledgeOrigin.AgentContributed,
    };

    /// <summary>Applies the workspace review policy to a contribution (pure; unit tested).</summary>
    public static (KnowledgeStatus Status, string Reason) DecideStatus(ActorContext actor, WorkspaceSettings settings, int verifiedEvidence, double confidence, bool flagged)
    {
        if (flagged) return (KnowledgeStatus.Proposed, "flagged by content safety checks");
        if (actor.Type == ActorType.System) return (KnowledgeStatus.Active, "system");
        if (actor.Type == ActorType.User && actor.CanReview) return (KnowledgeStatus.Active, "authored by a reviewer");
        return settings.ReviewPolicy switch
        {
            ReviewPolicy.ManualReview => (KnowledgeStatus.Proposed, "workspace requires manual review"),
            ReviewPolicy.AutoAcceptWithEvidence when verifiedEvidence == 0 => (KnowledgeStatus.Proposed, "no evidence could be verified against the index"),
            ReviewPolicy.AutoAcceptWithEvidence when confidence < settings.AutoAcceptMinConfidence => (KnowledgeStatus.Proposed, $"confidence {confidence:0.00} below auto-accept threshold {settings.AutoAcceptMinConfidence:0.00}"),
            ReviewPolicy.AutoAcceptWithEvidence => (KnowledgeStatus.Active, $"auto-accepted with {verifiedEvidence} verified evidence"),
            ReviewPolicy.AutoAcceptTrusted when actor.Scopes.HasFlag(AgentScopes.Review) => (KnowledgeStatus.Active, "auto-accepted from a trusted contributor"),
            _ => (KnowledgeStatus.Proposed, "awaiting review by a trusted reviewer"),
        };
    }

    private async Task<ProposeKnowledgeResult> ProposeUpdateAsync(ActorContext actor, WorkspaceSettings settings, Guid targetId, ProposeKnowledgeRequest request,
        string title, string content, List<KnowledgeEvidence> evidence, double confidence, bool flagged, List<string> warnings, CancellationToken ct)
    {
        var target = await db.KnowledgeEntries.Include(e => e.Evidence).FirstOrDefaultAsync(e => e.Id == targetId && e.WorkspaceId == actor.WorkspaceId, ct)
                     ?? throw new KeyNotFoundException($"Knowledge entry {targetId} not found.");
        if (!actor.CanAccessRepository(target.RepositoryId)) throw new UnauthorizedAccessException("No access to this knowledge entry.");
        if (target.Status is KnowledgeStatus.Merged or KnowledgeStatus.Rejected)
            throw new InvalidOperationException($"Entry {targetId} is {target.Status}; propose new knowledge instead.");
        var hash = KnowledgeWriter.Hash(request.Type, title, content);
        if (hash == target.ContentHash)
        {
            if (evidence.Count > 0) { writer.AddEvidence(target, evidence); await db.SaveChangesAsync(ct); }
            return new ProposeKnowledgeResult(target.Id, target.Status, "No content change; any new evidence was attached.", null, warnings);
        }

        var verified = evidence.Count(e => e.Verified);
        var protectedTarget = target.Verification == VerificationStatus.Verified || target.Origin == KnowledgeOrigin.HumanAuthored;
        var canApply = actor.CanReview || actor.Type == ActorType.System || (!protectedTarget && DecideStatus(actor, settings, verified, confidence, flagged).Status == KnowledgeStatus.Active);
        if (canApply && !flagged)
        {
            writer.ApplyContent(target, title, content, request.Tags ?? target.Tags, request.Type, actor.Name, $"updated by {actor.Type.ToString().ToLowerInvariant()} {actor.Name}");
            writer.AddEvidence(target, evidence);
            if (actor.Type == ActorType.User) target.Origin = KnowledgeOrigin.HumanAuthored;
            target.Verification = actor.Type == ActorType.User && actor.CanReview ? VerificationStatus.Verified : VerificationStatus.Unverified;
            target.Confidence = actor.Type == ActorType.Agent ? Math.Min(target.Confidence, confidence) : confidence;
            await writer.EmbedAsync([target], ct);
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(actor, "knowledge.update", "knowledge", target.Id.ToString(), new { target.Title, target.Version }, ct);
            await writer.PublishAsync(actor.WorkspaceId, target.Id, "updated", target.Status, target.Title, ct);
            return new ProposeKnowledgeResult(target.Id, target.Status, $"Update applied as version {target.Version}; previous content kept in history.", null, warnings);
        }

        // Stored as a separate Proposed entry linked by SourceKey; approving it applies the change to the target.
        var proposal = new KnowledgeEntry
        {
            WorkspaceId = actor.WorkspaceId, RepositoryId = target.RepositoryId, Type = request.Type, Title = title, Content = content,
            Tags = KnowledgeWriter.NormalizeTags(request.Tags ?? target.Tags), ContentHash = hash, Confidence = confidence, Status = KnowledgeStatus.Proposed,
            Origin = OriginFor(actor), CreatedBy = actor.Name, CreatedByType = actor.Type, CreatedByAgentId = actor.AgentId,
            SourceKey = UpdateOfPrefix + target.Id,
        };
        foreach (var ev in evidence) { ev.KnowledgeEntryId = proposal.Id; proposal.Evidence.Add(ev); }
        await writer.EmbedAsync([proposal], ct);
        db.KnowledgeEntries.Add(proposal);
        writer.AddRevision(proposal, actor.Name, $"proposed revision of {target.Id}");
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(actor, "knowledge.propose-update", "knowledge", proposal.Id.ToString(), new { targetId = target.Id, proposal.Title }, ct);
        await writer.PublishAsync(actor.WorkspaceId, proposal.Id, "created", proposal.Status, proposal.Title, ct);
        return new ProposeKnowledgeResult(proposal.Id, KnowledgeStatus.Proposed,
            $"Proposed as a revision of {target.Id} ({(protectedTarget ? "target is verified/human-authored" : "per review policy")}); awaiting review.", null, warnings);
    }

    private async Task CorroborateAsync(KnowledgeEntry existing, ActorContext actor, List<KnowledgeEvidence> evidence, CancellationToken ct)
    {
        writer.AddEvidence(existing, evidence.Where(e => e.Verified));
        existing.Confidence = Math.Round(Math.Min(0.99, existing.Confidence + 0.03), 4);
        existing.LastValidatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(actor, "knowledge.corroborate", "knowledge", existing.Id.ToString(), new { existing.Title, confidence = existing.Confidence }, ct);
        await writer.PublishAsync(actor.WorkspaceId, existing.Id, "corroborated", existing.Status, existing.Title, ct);
    }

    /// <summary>Near-duplicate: same type and (cosine ≥ 0.92, or near-identical title with related content).</summary>
    private async Task<KnowledgeEntry?> FindNearDuplicateAsync(KnowledgeEntry candidate, CancellationToken ct)
    {
        Guid? id = null;
        if (candidate.Embedding is not null)
        {
            var v = candidate.Embedding.ToArray();
            var top = await Sql.ScoredAsync(dataSource,
                "SELECT k.id, 1 - (k.embedding <=> @v) FROM knowledge_entries k WHERE k.workspace_id = @ws AND k.type = @type AND k.status IN (0, 1, 2) " +
                "AND k.embedding IS NOT NULL AND k.embedding_model = @model AND vector_dims(k.embedding) = @dims ORDER BY k.embedding <=> @v LIMIT 1",
                [new("ws", candidate.WorkspaceId), new("type", (int)candidate.Type), Sql.Vec("v", v), new("model", candidate.EmbeddingModel!), new("dims", v.Length)], ct);
            if (top.Count > 0 && top[0].Score >= NearDuplicateCosine) id = top[0].Id;
        }
        if (id is null)
        {
            var byTitle = await Sql.ScoredAsync(dataSource,
                "SELECT k.id, similarity(lower(k.title), lower(@t)) AS s FROM knowledge_entries k WHERE k.workspace_id = @ws AND k.type = @type " +
                "AND k.status IN (0, 1, 2) AND lower(k.title) % lower(@t) ORDER BY s DESC LIMIT 1",
                [new("ws", candidate.WorkspaceId), new("type", (int)candidate.Type), new("t", candidate.Title)], ct);
            if (byTitle.Count > 0 && byTitle[0].Score >= 0.85)
            {
                var other = await db.KnowledgeEntries.AsNoTracking().FirstAsync(e => e.Id == byTitle[0].Id, ct);
                var related = other.Embedding is null || candidate.Embedding is null || other.EmbeddingModel != candidate.EmbeddingModel
                    ? Jaccard(other.Content, candidate.Content) >= 0.5
                    : AI.HashEmbedder.Cosine(other.Embedding.ToArray(), candidate.Embedding.ToArray()) >= 0.75;
                if (related) id = other.Id;
            }
        }
        return id is null ? null : await db.KnowledgeEntries.Include(e => e.Evidence).FirstOrDefaultAsync(e => e.Id == id, ct);
    }

    internal static double Jaccard(string a, string b)
    {
        var sa = QueryAnalysis.Analyze(a).Keywords.ToHashSet();
        var sb = QueryAnalysis.Analyze(b).Keywords.ToHashSet();
        if (sa.Count == 0 && sb.Count == 0) return 1;
        return (double)sa.Intersect(sb).Count() / Math.Max(1, sa.Union(sb).Count());
    }

    /// <summary>Checks each evidence item against the index: file must exist in that repository; lines in range; excerpt present.</summary>
    private async Task<List<KnowledgeEvidence>> ValidateEvidenceAsync(ActorContext actor, List<Repository> repos, Repository? primary, IReadOnlyList<EvidenceInput>? inputs, List<string> warnings, CancellationToken ct)
    {
        var result = new List<KnowledgeEvidence>();
        foreach (var input in (inputs ?? []).Take(20))
        {
            var evRepo = primary;
            if (!string.IsNullOrWhiteSpace(input.Repository))
            {
                evRepo = KnowledgeQueryService.Resolve(repos, input.Repository);
                if (evRepo is null) warnings.Add($"Evidence repository '{Clip(input.Repository, 60)}' not found.");
            }
            if (evRepo is not null && !actor.CanAccessRepository(evRepo.Id)) { warnings.Add($"No access to repository '{evRepo.Name}'; evidence ignored."); continue; }
            var path = KnowledgeWriter.NormalizePath(input.FilePath);
            var url = input.Url is { } u && Uri.TryCreate(u.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http") ? uri.ToString() : null;
            if (path.Length == 0 && url is null) continue;
            var ev = new KnowledgeEvidence
            {
                RepositoryId = evRepo?.Id, FilePath = path.Length == 0 ? null : path, StartLine = input.StartLine is > 0 ? input.StartLine : null,
                EndLine = input.EndLine is > 0 ? input.EndLine : null, Url = url, CommitSha = Clip(input.CommitSha, 64),
                Excerpt = input.Excerpt is null ? null : Clip(ContentSanitizer.StripInvisible(input.Excerpt, out _), 2000),
            };
            if (path.Length > 0)
            {
                var file = await FindFileAsync(actor, repos, evRepo, path, ct);
                if (file is null) warnings.Add($"Evidence file '{Clip(path, 120)}' was not found in the index; kept as unverified.");
                else
                {
                    ev.RepositoryId = file.RepositoryId;
                    ev.FilePath = file.Path;
                    ev.FileContentHash = file.ContentHash;
                    ev.CommitSha ??= file.CommitSha;
                    var ok = true;
                    if (ev.StartLine is { } sl && sl > file.LineCount) { ok = false; warnings.Add($"{file.Path}: line {sl} is beyond the end of the file ({file.LineCount} lines)."); }
                    if (ok && !string.IsNullOrWhiteSpace(ev.Excerpt) && !await ExcerptExistsAsync(file.Id, ev.Excerpt, ct))
                    { ok = false; warnings.Add($"{file.Path}: excerpt not found in indexed code; evidence kept as unverified."); }
                    if (ev.StartLine is { } line)
                        ev.SymbolId = await db.CodeSymbols.AsNoTracking().Where(s => s.FileId == file.Id && s.StartLine <= line && s.EndLine >= line)
                            .OrderBy(s => s.EndLine - s.StartLine).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
                    ev.Verified = ok;
                }
            }
            result.Add(ev);
        }
        return result;
    }

    private async Task<SourceFile?> FindFileAsync(ActorContext actor, List<Repository> repos, Repository? repo, string path, CancellationToken ct)
    {
        var allowed = repos.Where(r => actor.CanAccessRepository(r.Id)).Select(r => r.Id).ToList();
        var q = db.SourceFiles.AsNoTracking().Where(f => f.WorkspaceId == actor.WorkspaceId && allowed.Contains(f.RepositoryId));
        if (repo is not null) q = q.Where(f => f.RepositoryId == repo.Id);
        var exact = await q.Where(f => f.Path == path).Take(2).ToListAsync(ct);
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1) return null; // ambiguous without a repository
        var lower = path.ToLowerInvariant();
        var fuzzy = await q.Where(f => f.Path.ToLower() == lower || f.Path.ToLower().EndsWith("/" + lower)).Take(2).ToListAsync(ct);
        return fuzzy.Count == 1 ? fuzzy[0] : null;
    }

    private async Task<bool> ExcerptExistsAsync(Guid fileId, string excerpt, CancellationToken ct)
    {
        var norm = System.Text.RegularExpressions.Regex.Replace(excerpt.Trim(), @"\s+", " ");
        if (norm.Length > 300) norm = norm[..300];
        if (norm.Length < 4) return true;
        await using var cmd = dataSource.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM code_symbols WHERE file_id = @f AND strpos(regexp_replace(content, '\\s+', ' ', 'g'), @x) > 0)");
        cmd.Parameters.AddWithValue("f", fileId);
        cmd.Parameters.AddWithValue("x", norm);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    // ================================================================== task learning & feedback

    public async Task<TaskLearningResult> SubmitTaskLearningAsync(ActorContext actor, TaskLearningRequest request, CancellationToken ct = default)
    {
        if (!actor.CanContribute) throw new UnauthorizedAccessException("The Contribute permission is required to submit task learnings.");
        if (string.IsNullOrWhiteSpace(request.Task)) throw new ArgumentException("Task is required.", nameof(request));
        var results = new List<ProposeKnowledgeResult>();
        var repos = await db.Repositories.AsNoTracking().Where(r => r.WorkspaceId == actor.WorkspaceId).ToListAsync(ct);
        var touched = (request.RepositoriesTouched ?? []).Select(n => KnowledgeQueryService.Resolve(repos, n)).Where(r => r is not null && actor.CanAccessRepository(r.Id)).Select(r => r!).Distinct().ToList();

        if (!string.IsNullOrWhiteSpace(request.Summary))
        {
            var evidence = new List<EvidenceInput>();
            foreach (var f in (request.FilesChanged ?? []).Where(f => !string.IsNullOrWhiteSpace(f)).Take(25))
            {
                var s = f.Trim();
                var colon = s.IndexOf(':');
                if (colon > 0 && KnowledgeQueryService.Resolve(repos, s[..colon]) is { } r) evidence.Add(new EvidenceInput(r.Name, s[(colon + 1)..]));
                else evidence.Add(new EvidenceInput(touched.Count == 1 ? touched[0].Name : null, s));
            }
            var content = $"**Task:** {request.Task.Trim()}\n\n**What was done / learned:** {request.Summary.Trim()}";
            if (touched.Count > 0) content += $"\n\n**Repositories:** {string.Join(", ", touched.Select(r => r.Name))}";
            if (request.FilesChanged is { Count: > 0 } files) content += $"\n\n**Files changed:** {string.Join(", ", files.Take(25))}";
            if (content.Length > ContentSanitizer.MaxContentLength) content = content[..ContentSanitizer.MaxContentLength];
            var title = "Solution: " + Clip(ColonyMarkdown.OneLine(request.Task.Trim()), 200);
            results.Add(await SafeProposeAsync(actor, new ProposeKnowledgeRequest(KnowledgeType.Solution, title, content, ["task-learning"],
                touched.Count == 1 ? touched[0].Name : null, evidence), ct));
        }
        foreach (var learning in (request.Learnings ?? []).Take(20))
            results.Add(await SafeProposeAsync(actor, learning, ct));

        var feedback = 0;
        foreach (var (ids, helpful) in new[] { (request.HelpfulKnowledgeIds, true), (request.UnhelpfulKnowledgeIds, false) })
            foreach (var id in (ids ?? []).Distinct().Take(50))
            {
                try { await RecordFeedbackAsync(actor, new FeedbackRequest(id, null, helpful, null, Clip(request.Task, 500)), ct); feedback++; }
                catch (Exception ex) when (ex is KeyNotFoundException or UnauthorizedAccessException) { logger.LogDebug("Feedback for {Id} skipped: {Message}", id, ex.Message); }
            }

        var accepted = results.Count(r => r.Status == KnowledgeStatus.Active);
        var proposed = results.Count(r => r.Status == KnowledgeStatus.Proposed);
        var dups = results.Count(r => r.DuplicateOfId is not null);
        var rejectedCount = results.Count(r => r.Status == KnowledgeStatus.Rejected);
        return new TaskLearningResult(results, feedback,
            $"Recorded {results.Count} contribution(s): {accepted} active, {proposed} awaiting review, {dups} corroborated existing, {rejectedCount} rejected; {feedback} feedback signal(s).");
    }

    private async Task<ProposeKnowledgeResult> SafeProposeAsync(ActorContext actor, ProposeKnowledgeRequest r, CancellationToken ct)
    {
        try { return await ProposeAsync(actor, r, ct); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        { return new ProposeKnowledgeResult(Guid.Empty, KnowledgeStatus.Rejected, ex.Message); }
    }

    public async Task RecordFeedbackAsync(ActorContext actor, FeedbackRequest request, CancellationToken ct = default)
    {
        if (!actor.CanRead) throw new UnauthorizedAccessException("Read access is required.");
        if (request.KnowledgeEntryId is null && request.SymbolId is null) throw new ArgumentException("knowledgeEntryId or symbolId is required.");
        KnowledgeEntry? entry = null;
        if (request.KnowledgeEntryId is { } kid)
        {
            entry = await db.KnowledgeEntries.FirstOrDefaultAsync(e => e.Id == kid && e.WorkspaceId == actor.WorkspaceId, ct)
                    ?? throw new KeyNotFoundException($"Knowledge entry {kid} not found.");
            if (!actor.CanAccessRepository(entry.RepositoryId)) throw new UnauthorizedAccessException("No access to this knowledge entry.");
        }
        if (request.SymbolId is { } sid)
        {
            var repoId = await db.CodeSymbols.AsNoTracking().Where(s => s.Id == sid && s.WorkspaceId == actor.WorkspaceId).Select(s => (Guid?)s.RepositoryId).FirstOrDefaultAsync(ct)
                         ?? throw new KeyNotFoundException($"Symbol {sid} not found.");
            if (!actor.CanAccessRepository(repoId)) throw new UnauthorizedAccessException("No access to this symbol.");
        }
        var comment = request.Comment is null ? null : Clip(sanitizer.SanitizeForAgent(ContentSanitizer.StripInvisible(request.Comment, out _), out _), 2000);
        db.KnowledgeFeedback.Add(new KnowledgeFeedback
        {
            WorkspaceId = actor.WorkspaceId, KnowledgeEntryId = request.KnowledgeEntryId, SymbolId = request.SymbolId, Helpful = request.Helpful,
            Comment = comment, TaskDescription = Clip(request.Task, 1000), Actor = actor.Name, ActorType = actor.Type, AgentId = actor.AgentId,
        });
        if (entry is not null)
        {
            if (request.Helpful) entry.UsefulCount++; else entry.NotUsefulCount++;
            entry.RankBoost = RankingMath.RankBoost(entry.UsefulCount, entry.NotUsefulCount, entry.RetrievalCount);
            if (!request.Helpful && entry.Status == KnowledgeStatus.Active && entry.NotUsefulCount >= 3 && entry.NotUsefulCount > 2 * entry.UsefulCount)
            {
                entry.Status = KnowledgeStatus.NeedsReview;
                entry.UpdatedAt = DateTimeOffset.UtcNow;
                writer.AddRevision(entry, "system", $"flagged for review after {entry.NotUsefulCount} unhelpful ratings");
            }
        }
        await db.SaveChangesAsync(ct);
        if (entry is not null) await writer.PublishAsync(actor.WorkspaceId, entry.Id, request.Helpful ? "feedback-helpful" : "feedback-unhelpful", entry.Status, entry.Title, ct);
    }

    // ================================================================== conflicts

    public async Task<ConflictDto> ReportConflictAsync(ActorContext actor, ConflictReportRequest request, CancellationToken ct = default)
    {
        if (!actor.CanContribute) throw new UnauthorizedAccessException("The Contribute permission is required to report conflicts.");
        sanitizer.ValidateContribution("conflict report", request.Description ?? "", out var rejected);
        if (rejected || string.IsNullOrWhiteSpace(request.Description)) throw new ArgumentException("A safe, non-empty description is required.");
        var entry = await LoadAccessibleAsync(actor, request.KnowledgeEntryId, ct);
        KnowledgeEntry? other = null;
        if (request.OtherEntryId is { } oid)
        {
            if (oid == entry.Id) throw new ArgumentException("An entry cannot conflict with itself.");
            other = await LoadAccessibleAsync(actor, oid, ct);
        }
        var existing = await db.KnowledgeConflicts.FirstOrDefaultAsync(c => c.WorkspaceId == actor.WorkspaceId && c.Status == ConflictStatus.Open &&
            c.KnowledgeEntryId == entry.Id && c.OtherEntryId == request.OtherEntryId && c.Kind == request.Kind, ct);
        if (existing is not null) return KnowledgeMapper.ToDto(existing, entry.Title, other?.Title);

        var conflict = new KnowledgeConflict
        {
            WorkspaceId = actor.WorkspaceId, KnowledgeEntryId = entry.Id, OtherEntryId = other?.Id, Kind = request.Kind,
            Description = Clip(ContentSanitizer.StripInvisible(request.Description.Trim(), out _), 4000)!, ReportedBy = actor.Name, ReportedByType = actor.Type,
        };
        db.KnowledgeConflicts.Add(conflict);
        if (request.Kind is ConflictKind.Contradiction or ConflictKind.Incorrect && entry.Verification != VerificationStatus.Disputed)
        {
            entry.Verification = VerificationStatus.Disputed;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            writer.AddRevision(entry, actor.Name, $"disputed: {request.Kind} reported");
        }
        else if (request.Kind == ConflictKind.Outdated && entry.Status == KnowledgeStatus.Active)
        {
            entry.Status = KnowledgeStatus.NeedsReview;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            writer.AddRevision(entry, actor.Name, "needs review: reported outdated");
        }
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(actor, "knowledge.conflict.report", "conflict", conflict.Id.ToString(), new { entryId = entry.Id, otherId = other?.Id, kind = request.Kind.ToString() }, ct);
        await writer.SafePublish(actor.WorkspaceId, ColonyEvents.ConflictChanged, new { id = conflict.Id, action = "reported", entryId = entry.Id, kind = conflict.Kind.ToString() }, ct);
        await writer.PublishAsync(actor.WorkspaceId, entry.Id, "disputed", entry.Status, entry.Title, ct);
        return KnowledgeMapper.ToDto(conflict, entry.Title, other?.Title);
    }

    public async Task<ConflictDto> ResolveConflictAsync(ActorContext actor, Guid conflictId, ResolveConflictRequest request, CancellationToken ct = default)
    {
        if (!actor.CanReview) throw new UnauthorizedAccessException("The Review permission is required to resolve conflicts.");
        var conflict = await db.KnowledgeConflicts.FirstOrDefaultAsync(c => c.Id == conflictId && c.WorkspaceId == actor.WorkspaceId, ct)
                       ?? throw new KeyNotFoundException($"Conflict {conflictId} not found.");
        if (conflict.Status != ConflictStatus.Open) throw new InvalidOperationException("Conflict is already closed.");
        var entry = await LoadAccessibleAsync(actor, conflict.KnowledgeEntryId, ct);
        var other = conflict.OtherEntryId is { } oid ? await db.KnowledgeEntries.Include(e => e.Evidence).FirstOrDefaultAsync(e => e.Id == oid && e.WorkspaceId == actor.WorkspaceId, ct) : null;
        var action = (request.Action ?? "").Trim().ToLowerInvariant();
        var note = string.IsNullOrWhiteSpace(request.Resolution) ? action : Clip(request.Resolution.Trim(), 2000)!;
        var changed = new List<KnowledgeEntry> { entry };

        switch (action)
        {
            case "keep-both":
                break;
            case "keep-entry":
                if (other is not null)
                {
                    other.Status = KnowledgeStatus.Superseded; other.SupersededById = entry.Id; other.UpdatedAt = DateTimeOffset.UtcNow;
                    writer.AddRevision(other, actor.Name, $"superseded by {entry.Id} (conflict resolved)");
                    changed.Add(other);
                }
                break;
            case "keep-other":
                if (other is not null) { entry.Status = KnowledgeStatus.Superseded; entry.SupersededById = other.Id; }
                else entry.Status = KnowledgeStatus.Outdated;
                entry.UpdatedAt = DateTimeOffset.UtcNow;
                writer.AddRevision(entry, actor.Name, $"{entry.Status.ToString().ToLowerInvariant()} (conflict resolved: {note})");
                if (other is not null) changed.Add(other);
                break;
            case "merge":
                if (other is null) throw new ArgumentException("Merge requires a conflict between two entries.");
                writer.Merge(entry, other, actor.Name, note);
                await writer.EmbedAsync([entry], ct);
                changed.Add(other);
                break;
            case "dismiss":
                break;
            default:
                throw new ArgumentException("Action must be one of: keep-both, keep-entry, keep-other, merge, dismiss.");
        }
        if (action != "keep-other")
        {
            var stillOpen = await db.KnowledgeConflicts.AnyAsync(c => c.Id != conflict.Id && c.Status == ConflictStatus.Open && c.KnowledgeEntryId == entry.Id, ct);
            if (!stillOpen && entry.Verification == VerificationStatus.Disputed)
            {
                await writer.RestoreVerificationAsync(entry, ct);
                writer.AddRevision(entry, actor.Name, $"dispute cleared ({action})");
            }
            if (conflict.Kind == ConflictKind.Outdated && action is "keep-entry" or "dismiss" or "keep-both" && entry.Status == KnowledgeStatus.NeedsReview)
                entry.Status = KnowledgeStatus.Active;
        }
        conflict.Status = action == "dismiss" ? ConflictStatus.Dismissed : ConflictStatus.Resolved;
        conflict.Resolution = $"{action}: {note}";
        conflict.ResolvedBy = actor.Name;
        conflict.ResolvedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(actor, "knowledge.conflict.resolve", "conflict", conflict.Id.ToString(), new { action, note }, ct);
        await writer.SafePublish(actor.WorkspaceId, ColonyEvents.ConflictChanged, new { id = conflict.Id, action = "resolved", resolution = action }, ct);
        foreach (var e in changed) await writer.PublishAsync(actor.WorkspaceId, e.Id, "conflict-resolved", e.Status, e.Title, ct);
        return KnowledgeMapper.ToDto(conflict, entry.Title, other?.Title);
    }

    private async Task<KnowledgeEntry> LoadAccessibleAsync(ActorContext actor, Guid id, CancellationToken ct)
    {
        var e = await db.KnowledgeEntries.Include(x => x.Evidence).FirstOrDefaultAsync(x => x.Id == id && x.WorkspaceId == actor.WorkspaceId, ct)
                ?? throw new KeyNotFoundException($"Knowledge entry {id} not found.");
        if (!actor.CanAccessRepository(e.RepositoryId)) throw new UnauthorizedAccessException("No access to this knowledge entry.");
        return e;
    }

    // ================================================================== review & edit

    public async Task<KnowledgeSummaryDto> ReviewAsync(ActorContext actor, Guid entryId, ReviewRequest request, CancellationToken ct = default)
    {
        if (!actor.CanReview) throw new UnauthorizedAccessException("The Review permission is required.");
        var e = await LoadAccessibleAsync(actor, entryId, ct);
        var action = (request.Action ?? "").Trim().ToLowerInvariant();
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? action : $"{action}: {Clip(request.Reason.Trim(), 400)}";
        var result = e;
        switch (action)
        {
            case "approve":
                if (e.Status is not (KnowledgeStatus.Proposed or KnowledgeStatus.NeedsReview or KnowledgeStatus.Active))
                    throw new InvalidOperationException($"Cannot approve an entry that is {e.Status}; use restore.");
                if (e.SourceKey?.StartsWith(UpdateOfPrefix, StringComparison.Ordinal) == true && e.Status == KnowledgeStatus.Proposed &&
                    Guid.TryParse(e.SourceKey[UpdateOfPrefix.Length..], out var targetId))
                {
                    var target = await LoadAccessibleAsync(actor, targetId, ct);
                    writer.ApplyContent(target, e.Title, e.Content, e.Tags, e.Type, actor.Name, $"approved revision proposed by {e.CreatedBy} ({e.Id})");
                    writer.AddEvidence(target, e.Evidence);
                    if (e.Origin == KnowledgeOrigin.AgentContributed && target.Origin != KnowledgeOrigin.HumanAuthored) target.Verification = VerificationStatus.Unverified;
                    target.ReviewedBy = actor.Name; target.ReviewedAt = DateTimeOffset.UtcNow;
                    if (target.Status is KnowledgeStatus.NeedsReview or KnowledgeStatus.Outdated) target.Status = KnowledgeStatus.Active;
                    await writer.EmbedAsync([target], ct);
                    e.Status = KnowledgeStatus.Merged; e.MergedIntoId = target.Id;
                    result = target;
                }
                else e.Status = KnowledgeStatus.Active;
                break;
            case "reject":
                e.Status = KnowledgeStatus.Rejected;
                break;
            case "verify":
                e.Verification = VerificationStatus.Verified;
                e.LastValidatedAt = DateTimeOffset.UtcNow;
                if (e.Status is KnowledgeStatus.Proposed or KnowledgeStatus.NeedsReview) e.Status = KnowledgeStatus.Active;
                break;
            case "dispute":
                e.Verification = VerificationStatus.Disputed;
                break;
            case "invalidate":
                e.Status = KnowledgeStatus.Outdated;
                break;
            case "restore":
                e.Status = KnowledgeStatus.Active;
                e.SupersededById = null;
                e.MergedIntoId = null;
                break;
            default:
                throw new ArgumentException("Action must be one of: approve, reject, verify, dispute, invalidate, restore.");
        }
        e.ReviewedBy = actor.Name;
        e.ReviewedAt = DateTimeOffset.UtcNow;
        e.UpdatedAt = DateTimeOffset.UtcNow;
        writer.AddRevision(e, actor.Name, reason);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(actor, "knowledge." + action, "knowledge", e.Id.ToString(), new { e.Title, status = e.Status.ToString(), verification = e.Verification.ToString(), request.Reason }, ct);
        await writer.PublishAsync(actor.WorkspaceId, e.Id, action, e.Status, e.Title, ct);
        if (!ReferenceEquals(result, e)) await writer.PublishAsync(actor.WorkspaceId, result.Id, "updated", result.Status, result.Title, ct);
        return KnowledgeMapper.ToSummary(result, await RepoNamesAsync(actor.WorkspaceId, ct));
    }

    public async Task<KnowledgeSummaryDto> EditAsync(ActorContext actor, Guid entryId, EditKnowledgeRequest request, CancellationToken ct = default)
    {
        if (!actor.CanContribute) throw new UnauthorizedAccessException("The Contribute permission is required to edit knowledge.");
        var warnings = sanitizer.ValidateContribution(request.Title, request.Content, out var rejected);
        if (rejected) throw new ArgumentException(string.Join(" ", warnings));
        var e = await LoadAccessibleAsync(actor, entryId, ct);
        var isOwner = actor.Type == ActorType.User && e.CreatedByType == ActorType.User && e.CreatedBy == actor.Name;
        if (actor.CanReview || isOwner || actor.Type == ActorType.System)
        {
            var title = ContentSanitizer.StripInvisible(request.Title.Trim(), out _);
            var content = ContentSanitizer.StripInvisible(request.Content.Trim(), out _);
            writer.ApplyContent(e, title, content, request.Tags ?? e.Tags, request.Type, actor.Name,
                "edited" + (string.IsNullOrWhiteSpace(request.Reason) ? "" : ": " + Clip(request.Reason.Trim(), 400)));
            if (actor.Type == ActorType.User)
            {
                e.Origin = KnowledgeOrigin.HumanAuthored; // human corrections win over re-extraction (extraction skips HumanAuthored)
                e.Verification = actor.CanReview ? VerificationStatus.Verified : VerificationStatus.Unverified;
                e.ReviewedBy = actor.CanReview ? actor.Name : e.ReviewedBy;
                e.ReviewedAt = actor.CanReview ? DateTimeOffset.UtcNow : e.ReviewedAt;
            }
            await writer.EmbedAsync([e], ct);
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(actor, "knowledge.edit", "knowledge", e.Id.ToString(), new { e.Title, e.Version, request.Reason }, ct);
            await writer.PublishAsync(actor.WorkspaceId, e.Id, "updated", e.Status, e.Title, ct);
            return KnowledgeMapper.ToSummary(e, await RepoNamesAsync(actor.WorkspaceId, ct));
        }
        var r = await ProposeAsync(actor, new ProposeKnowledgeRequest(request.Type ?? e.Type, request.Title, request.Content, request.Tags ?? e.Tags, UpdatesEntryId: entryId), ct);
        if (r.Id == Guid.Empty) throw new ArgumentException(r.Message);
        var created = await db.KnowledgeEntries.AsNoTracking().Include(x => x.Evidence).FirstAsync(x => x.Id == r.Id, ct);
        return KnowledgeMapper.ToSummary(created, await RepoNamesAsync(actor.WorkspaceId, ct));
    }

    private Task<Dictionary<Guid, string>> RepoNamesAsync(Guid ws, CancellationToken ct) =>
        db.Repositories.AsNoTracking().Where(r => r.WorkspaceId == ws).ToDictionaryAsync(r => r.Id, r => r.Name, ct);

    // ================================================================== retrieval signals & gaps

    public async Task RecordRetrievalAsync(Guid workspaceId, string query, IReadOnlyList<Guid> knowledgeIds, double bestScore, CancellationToken ct = default)
    {
        if (knowledgeIds.Count > 0)
        {
            await using var cmd = dataSource.CreateCommand(
                "UPDATE knowledge_entries SET retrieval_count = retrieval_count + 1, last_retrieved_at = now() WHERE workspace_id = @ws AND id = ANY(@ids)");
            cmd.Parameters.AddWithValue("ws", workspaceId);
            cmd.Parameters.Add(Sql.Uuids("ids", knowledgeIds.Distinct()));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        var normalized = QueryAnalysis.Normalize(query);
        if (normalized.Length < 3) return;
        if (knowledgeIds.Count == 0 || bestScore < GapThreshold)
        {
            await using var cmd = dataSource.CreateCommand(
                "INSERT INTO knowledge_gaps (id, workspace_id, query, normalized_query, occurrences, best_score, status, first_seen_at, last_seen_at) " +
                "VALUES (@id, @ws, @q, @nq, 1, @s, 0, now(), now()) " +
                "ON CONFLICT (workspace_id, normalized_query) DO UPDATE SET occurrences = knowledge_gaps.occurrences + 1, best_score = EXCLUDED.best_score, " +
                "query = EXCLUDED.query, last_seen_at = now(), status = CASE WHEN knowledge_gaps.status = 1 THEN 0 ELSE knowledge_gaps.status END");
            cmd.Parameters.AddWithValue("id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("ws", workspaceId);
            cmd.Parameters.AddWithValue("q", Clip(query.Trim(), 1000)!);
            cmd.Parameters.AddWithValue("nq", normalized);
            cmd.Parameters.AddWithValue("s", Math.Round(bestScore, 4));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var cmd = dataSource.CreateCommand(
                "UPDATE knowledge_gaps SET status = 1, best_score = @s, last_seen_at = now() WHERE workspace_id = @ws AND normalized_query = @nq AND status = 0");
            cmd.Parameters.AddWithValue("ws", workspaceId);
            cmd.Parameters.AddWithValue("nq", normalized);
            cmd.Parameters.AddWithValue("s", Math.Round(bestScore, 4));
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    // ================================================================== dashboard queries

    public async Task<LearningStatsDto> GetStatsAsync(ActorContext actor, int days, CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 365);
        var ws = actor.WorkspaceId;
        var since = DateTimeOffset.UtcNow.AddDays(-days);
        var entries = db.KnowledgeEntries.AsNoTracking().Where(e => e.WorkspaceId == ws);
        var byStatus = await entries.GroupBy(e => e.Status).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var verified = await entries.CountAsync(e => (e.Status == KnowledgeStatus.Active || e.Status == KnowledgeStatus.NeedsReview) && e.Verification == VerificationStatus.Verified, ct);
        var conflicts = await db.KnowledgeConflicts.AsNoTracking().Where(c => c.WorkspaceId == ws).GroupBy(c => c.Status).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var openGaps = await db.KnowledgeGaps.AsNoTracking().CountAsync(g => g.WorkspaceId == ws && g.Status == GapStatus.Open, ct);
        var agentContribs = await entries.CountAsync(e => e.CreatedByType == ActorType.Agent && e.CreatedAt >= since, ct);
        var fb = await db.KnowledgeFeedback.AsNoTracking().Where(f => f.WorkspaceId == ws && f.CreatedAt >= since).GroupBy(f => f.Helpful).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var helpful = fb.Where(x => x.Key).Sum(x => x.Count);
        var totalFb = fb.Sum(x => x.Count);
        var retrievals = await db.ToolInvocations.AsNoTracking().CountAsync(t => t.WorkspaceId == ws && t.CreatedAt >= since, ct);

        var start = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero).AddDays(-(days - 1));
        var created = await DailyAsync("SELECT (created_at AT TIME ZONE 'UTC')::date, COUNT(*)::float8 FROM knowledge_entries WHERE workspace_id = @ws AND created_at >= @since AND status NOT IN (4, 6) GROUP BY 1", ws, start, ct);
        long baseline;
        await using (var cmd = dataSource.CreateCommand("SELECT COUNT(*) FROM knowledge_entries WHERE workspace_id = @ws AND created_at < @since AND status NOT IN (4, 6)"))
        {
            cmd.Parameters.AddWithValue("ws", ws);
            cmd.Parameters.AddWithValue("since", start);
            baseline = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        }
        var helpfulDaily = await DailyAsync("SELECT (created_at AT TIME ZONE 'UTC')::date, COUNT(*)::float8 FROM knowledge_feedback WHERE workspace_id = @ws AND created_at >= @since AND helpful GROUP BY 1", ws, start, ct);
        var unhelpfulDaily = await DailyAsync("SELECT (created_at AT TIME ZONE 'UTC')::date, COUNT(*)::float8 FROM knowledge_feedback WHERE workspace_id = @ws AND created_at >= @since AND NOT helpful GROUP BY 1", ws, start, ct);

        var growth = new List<TimeSeriesPointDto>();
        var good = new List<TimeSeriesPointDto>();
        var bad = new List<TimeSeriesPointDto>();
        double running = baseline;
        for (var i = 0; i < days; i++)
        {
            var day = DateOnly.FromDateTime(start.UtcDateTime.AddDays(i));
            running += created.GetValueOrDefault(day);
            growth.Add(new TimeSeriesPointDto(day, running));
            good.Add(new TimeSeriesPointDto(day, helpfulDaily.GetValueOrDefault(day)));
            bad.Add(new TimeSeriesPointDto(day, unhelpfulDaily.GetValueOrDefault(day)));
        }
        return new LearningStatsDto(
            byStatus.GetValueOrDefault(KnowledgeStatus.Proposed), byStatus.GetValueOrDefault(KnowledgeStatus.Active), verified, byStatus.GetValueOrDefault(KnowledgeStatus.Outdated),
            conflicts.GetValueOrDefault(ConflictStatus.Open), conflicts.GetValueOrDefault(ConflictStatus.Resolved) + conflicts.GetValueOrDefault(ConflictStatus.Dismissed),
            openGaps, agentContribs, totalFb == 0 ? 0 : Math.Round((double)helpful / totalFb, 3), retrievals, growth, good, bad);
    }

    private async Task<Dictionary<DateOnly, double>> DailyAsync(string sql, Guid ws, DateTimeOffset since, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(sql);
        cmd.Parameters.AddWithValue("ws", ws);
        cmd.Parameters.AddWithValue("since", since);
        var d = new Dictionary<DateOnly, double>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) d[r.GetFieldValue<DateOnly>(0)] = r.GetDouble(1);
        return d;
    }

    public async Task<IReadOnlyList<LearningTimelineItemDto>> GetTimelineAsync(ActorContext actor, int limit, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 500);
        var ws = actor.WorkspaceId;
        var items = new List<LearningTimelineItemDto>();

        var revisions = await (from r in db.KnowledgeRevisions.AsNoTracking()
                               join e in db.KnowledgeEntries.AsNoTracking() on r.KnowledgeEntryId equals e.Id
                               where e.WorkspaceId == ws
                               orderby r.CreatedAt descending
                               select new { r.CreatedAt, r.ChangeReason, r.Title, r.ChangedBy, r.KnowledgeEntryId, r.Version, r.Status, e.RepositoryId }).Take(limit).ToListAsync(ct);
        items.AddRange(revisions.Where(r => actor.CanAccessRepository(r.RepositoryId)).Select(r =>
            new LearningTimelineItemDto(r.CreatedAt, RevisionKind(r.ChangeReason), r.Title, r.ChangedBy, r.KnowledgeEntryId, $"v{r.Version} · {r.Status} · {r.ChangeReason}")));

        var feedback = await (from f in db.KnowledgeFeedback.AsNoTracking()
                              join e in db.KnowledgeEntries.AsNoTracking() on f.KnowledgeEntryId equals e.Id
                              where f.WorkspaceId == ws
                              orderby f.CreatedAt descending
                              select new { f.CreatedAt, f.Helpful, e.Title, f.Actor, f.KnowledgeEntryId, f.Comment, e.RepositoryId }).Take(limit).ToListAsync(ct);
        items.AddRange(feedback.Where(f => actor.CanAccessRepository(f.RepositoryId)).Select(f =>
            new LearningTimelineItemDto(f.CreatedAt, f.Helpful ? "feedback-helpful" : "feedback-unhelpful", f.Title, f.Actor, f.KnowledgeEntryId, f.Comment)));

        var conflicts = await db.KnowledgeConflicts.AsNoTracking().Where(c => c.WorkspaceId == ws).OrderByDescending(c => c.CreatedAt).Take(limit).ToListAsync(ct);
        foreach (var c in conflicts)
        {
            items.Add(new LearningTimelineItemDto(c.CreatedAt, "conflict-reported", $"{c.Kind} conflict", c.ReportedBy, c.KnowledgeEntryId, c.Description));
            if (c.ResolvedAt is { } at) items.Add(new LearningTimelineItemDto(at, "conflict-resolved", $"{c.Kind} conflict {c.Status.ToString().ToLowerInvariant()}", c.ResolvedBy, c.KnowledgeEntryId, c.Resolution));
        }

        var corroborations = await db.AuditLogs.AsNoTracking().Where(a => a.WorkspaceId == ws && (a.Action == "knowledge.corroborate" || a.Action == "knowledge.propose.rejected"))
            .OrderByDescending(a => a.CreatedAt).Take(limit).ToListAsync(ct);
        items.AddRange(corroborations.Select(a => new LearningTimelineItemDto(a.CreatedAt, a.Action == "knowledge.corroborate" ? "corroborated" : "contribution-rejected",
            a.Action == "knowledge.corroborate" ? "Knowledge corroborated" : "Contribution rejected", a.Actor, Guid.TryParse(a.TargetId, out var t) ? t : null, a.Details)));

        var gaps = await db.KnowledgeGaps.AsNoTracking().Where(g => g.WorkspaceId == ws).OrderByDescending(g => g.FirstSeenAt).Take(Math.Min(limit, 50)).ToListAsync(ct);
        items.AddRange(gaps.Select(g => new LearningTimelineItemDto(g.FirstSeenAt, "gap-detected", ColonyMarkdown.OneLine(g.Query), null, null, $"{g.Occurrences} occurrence(s), best score {g.BestScore:0.00}")));

        return items.OrderByDescending(i => i.At).Take(limit).ToList();
    }

    internal static string RevisionKind(string? reason)
    {
        var r = (reason ?? "").ToLowerInvariant();
        if (r.StartsWith("created", StringComparison.Ordinal) || r.StartsWith("extracted", StringComparison.Ordinal)) return "created";
        if (r.StartsWith("proposed revision", StringComparison.Ordinal)) return "proposed-update";
        if (r.StartsWith("merged", StringComparison.Ordinal)) return "merged";
        foreach (var (k, label) in new[] { ("approve", "approved"), ("reject", "rejected"), ("verify", "verified"), ("dispute", "disputed"), ("invalidate", "invalidated"), ("restore", "restored") })
            if (r.StartsWith(k, StringComparison.Ordinal)) return label;
        if (r.StartsWith("disputed", StringComparison.Ordinal)) return "disputed";
        if (r.Contains("needs review", StringComparison.Ordinal) || r.Contains("flagged", StringComparison.Ordinal)) return "flagged";
        if (r.Contains("outdated", StringComparison.Ordinal) || r.Contains("superseded", StringComparison.Ordinal)) return "outdated";
        return "updated";
    }

    public async Task<IReadOnlyList<ConflictDto>> ListConflictsAsync(ActorContext actor, ConflictStatus? status, CancellationToken ct = default)
    {
        var q = db.KnowledgeConflicts.AsNoTracking().Where(c => c.WorkspaceId == actor.WorkspaceId);
        if (status is { } s) q = q.Where(c => c.Status == s);
        var list = await q.OrderByDescending(c => c.CreatedAt).Take(300).ToListAsync(ct);
        var ids = list.SelectMany(c => new[] { c.KnowledgeEntryId, c.OtherEntryId ?? Guid.Empty }).Distinct().ToList();
        var entries = await db.KnowledgeEntries.AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.Title, e.RepositoryId }).ToDictionaryAsync(e => e.Id, ct);
        return list.Where(c => entries.TryGetValue(c.KnowledgeEntryId, out var e) && actor.CanAccessRepository(e.RepositoryId))
            .Select(c => KnowledgeMapper.ToDto(c, entries[c.KnowledgeEntryId].Title, c.OtherEntryId is { } o && entries.TryGetValue(o, out var oe) ? oe.Title : null)).ToList();
    }

    public async Task<IReadOnlyList<GapDto>> ListGapsAsync(ActorContext actor, CancellationToken ct = default)
    {
        var gaps = await db.KnowledgeGaps.AsNoTracking().Where(g => g.WorkspaceId == actor.WorkspaceId)
            .OrderBy(g => g.Status).ThenByDescending(g => g.Occurrences).ThenByDescending(g => g.LastSeenAt).Take(200).ToListAsync(ct);
        return gaps.Select(g => new GapDto(g.Id, g.Query, g.Occurrences, g.BestScore, g.Status, g.LastSeenAt)).ToList();
    }

    private static string? Clip(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
