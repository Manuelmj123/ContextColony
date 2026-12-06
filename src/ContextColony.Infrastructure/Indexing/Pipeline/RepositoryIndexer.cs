using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ContextColony.Application.Indexing;
using ContextColony.Application.Knowledge;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Indexing.Analysis;
using ContextColony.Infrastructure.Indexing.Files;
using ContextColony.Infrastructure.Indexing.Git;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ContextColony.Infrastructure.Indexing.Pipeline;

/// <summary>Counters recorded in the job's <c>stats</c> JSON.</summary>
public sealed class IndexStats
{
    public string Mode { get; set; } = "full";
    public string? FromCommit { get; set; }
    public string? ToCommit { get; set; }
    public int FilesScanned { get; set; }
    public int FilesChanged { get; set; }
    public int FilesUnchanged { get; set; }
    public int FilesDeleted { get; set; }
    public int FilesSkipped { get; set; }
    public int Symbols { get; set; }
    public int Edges { get; set; }
    public int SecretsRedacted { get; set; }
    public int CrossRepoLinks { get; set; }
    public int Embedded { get; set; }
    public int KnowledgeUpdated { get; set; }
    public bool EmbeddingDeferred { get; set; }
    public long DurationMs { get; set; }
}

/// <summary>
/// The indexing engine: sync → diff → analyze → persist → link → profile → embed → learn.
/// <para><b>Idempotent and crash-safe.</b> Every step converges when re-run: files are upserted by (repo, path) and
/// skipped when their content hash is unchanged; a file's symbols are replaced atomically with its row; graph edges for
/// a file are deleted and re-inserted <i>before</i> its row is updated (so a crash can only leave a file looking
/// "changed", never "done but without edges"); <c>LastIndexedCommit</c> advances only after everything is persisted.</para>
/// <para><b>Memory stays flat</b>: files are processed in batches with <c>SaveChanges</c> + <c>ChangeTracker.Clear()</c>.</para>
/// <para><b>Optional stages never fail the index</b>: embeddings (backfilled later) and knowledge extraction (owned by the
/// knowledge services, resolved lazily from DI) are wrapped in try/catch.</para>
/// </summary>
public sealed class RepositoryIndexer(
    ColonyDbContext db,
    IGitService git,
    ILanguageDetector detector,
    ISecretScanner secrets,
    AnalysisPipeline pipeline,
    GraphWriter graph,
    CrossRepositoryResolver resolver,
    ProfileBuilder profiles,
    EmbeddingIndexer embeddings,
    IndexingEvents events,
    IJobQueue jobs,
    NpgsqlDataSource dataSource,
    IServiceProvider services,
    ILogger<RepositoryIndexer> logger)
{
    private const int BatchFiles = 50;
    private const long BatchBytes = 8 * 1024 * 1024;
    private const int MaxSymbolsPerFile = 2000;

    private sealed record PreparedFile(string Path, string Language, string Hash, long Size, int LineCount, bool Redacted, AnalysisResult Analysis);

    public async Task<JobResult> RunAsync(IndexingJob job, bool forceFull, IJobProgress progress, CancellationToken ct)
    {
        if (job.RepositoryId is not { } repoId) return new JobResult(false, "Job has no repository.");
        var sw = Stopwatch.StartNew();
        var runStart = DateTimeOffset.UtcNow;
        var stats = new IndexStats();
        var repo = await db.Repositories.AsNoTracking().FirstOrDefaultAsync(r => r.Id == repoId, ct);
        if (repo is null) return new JobResult(false, "Repository not found (deleted?).");
        var workspaceId = repo.WorkspaceId;

        try
        {
            repo = await MutateAsync(repoId, r => { r.Status = RepositoryStatus.Syncing; }, "syncing", ct) ?? repo;
            await progress.ReportAsync(2, $"Syncing {repo.Name}", ct);
            var checkout = await git.SyncAsync(repo, ct);
            // A local folder is indexed as it is checked out; the configured branch is never used for it. Record the
            // branch actually found ("local" for a plain folder) so the dashboard does not show the "main" default.
            if (repo.Provider == RepositoryProvider.Local && !string.IsNullOrWhiteSpace(checkout.Branch) && checkout.Branch != "HEAD" && checkout.Branch != repo.Branch)
                repo = await MutateAsync(repoId, r => { r.Branch = checkout.Branch; }, "branch", ct) ?? repo;
            var isGit = !GitService.IsLocalSha(checkout.HeadSha);
            var full = forceFull || repo.LastIndexedCommit is null || GitService.IsLocalSha(repo.LastIndexedCommit) == isGit;
            stats.FromCommit = repo.LastIndexedCommit;
            stats.ToCommit = checkout.HeadSha;
            await SetJobCommitsAsync(job.Id, repo.LastIndexedCommit, checkout.HeadSha, ct);

            if (!full && checkout.HeadSha == repo.LastIndexedCommit)
            {
                stats.Mode = "noop";
                repo = await MutateAsync(repoId, r => { r.Status = RepositoryStatus.Ready; r.LastError = null; r.LastSyncedAt = DateTimeOffset.UtcNow; }, "synced", ct) ?? repo;
                // repair work a crashed earlier run may have left behind
                stats.Embedded = await EmbedSafelyAsync(repo, progress, stats, ct);
                stats.DurationMs = sw.ElapsedMilliseconds;
                return new JobResult(true, $"Up to date at {Short(checkout.HeadSha)}", stats);
            }

            repo = await MutateAsync(repoId, r => { r.Status = RepositoryStatus.Indexing; r.LastSyncedAt = DateTimeOffset.UtcNow; }, "indexing", ct) ?? repo;
            await progress.ReportAsync(8, "Listing files", ct);

            // ---- determine the work
            var policy = repo.Policy ?? new IndexingPolicy();
            var allFiles = await git.ListFilesAsync(checkout.LocalPath, ct);
            var candidates = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in allFiles)
            {
                var path = raw.Replace('\\', '/').TrimStart('/');
                if (path.Length == 0 || path.StartsWith(".git/", StringComparison.Ordinal)) continue;
                if (!GlobMatcher.IsIncluded(path, policy) || secrets.IsSensitiveFile(path) || detector.Detect(path) is null) { stats.FilesSkipped++; continue; }
                candidates.Add(path);
            }
            stats.FilesScanned = candidates.Count;

            var existing = await db.SourceFiles.AsNoTracking().Where(f => f.RepositoryId == repoId)
                .Select(f => new { f.Path, f.ContentHash }).ToDictionaryAsync(f => f.Path, f => f.ContentHash, StringComparer.Ordinal, ct);
            var deleted = existing.Keys.Where(p => !candidates.Contains(p)).ToList();
            List<string> toProcess;
            if (full) toProcess = [.. candidates];
            else if (isGit)
            {
                try
                {
                    var changes = await git.GetChangesAsync(checkout.LocalPath, repo.LastIndexedCommit!, checkout.HeadSha, ct);
                    var changed = changes.Where(c => c.Type != FileChangeType.Deleted).Select(c => c.Path.Replace('\\', '/')).Where(candidates.Contains);
                    var added = candidates.Where(p => !existing.ContainsKey(p));
                    toProcess = changed.Concat(added).Distinct(StringComparer.Ordinal).ToList();
                    stats.Mode = "incremental";
                }
                catch (GitHistoryUnavailableException ex)
                {
                    logger.LogInformation("Incremental diff unavailable for {Repo} ({Reason}); running a full index.", repo.Name, ex.Message);
                    full = true;
                    toProcess = [.. candidates];
                }
            }
            else
            {
                toProcess = [.. candidates]; // plain folder: content hashes decide
                stats.Mode = "incremental";
            }
            if (full) stats.Mode = "full";
            toProcess.Sort(StringComparer.Ordinal);

            if (full) await graph.DeleteRepositoryEdgesAsync(workspaceId, repoId, null, ct);
            if (deleted.Count > 0)
            {
                await graph.DeleteRepositoryEdgesAsync(workspaceId, repoId, deleted, ct);
                foreach (var chunk in deleted.Chunk(500))
                    await db.SourceFiles.Where(f => f.RepositoryId == repoId && chunk.Contains(f.Path)).ExecuteDeleteAsync(ct); // symbols cascade
                stats.FilesDeleted = deleted.Count;
            }

            // ---- analyze + persist in batches
            var hints = new RepositoryProfile();
            var processed = 0;
            var batch = new List<PreparedFile>();
            long batchBytes = 0;
            foreach (var path in toProcess)
            {
                ct.ThrowIfCancellationRequested();
                processed++;
                var prepared = await PrepareAsync(checkout.LocalPath, path, policy, full ? null : existing.GetValueOrDefault(path), stats, ct);
                if (prepared != null)
                {
                    batch.Add(prepared);
                    batchBytes += prepared.Size;
                    ProfileMerge.Into(hints, prepared.Analysis.ProfileHints);
                }
                if (batch.Count >= BatchFiles || batchBytes >= BatchBytes)
                {
                    await PersistBatchAsync(repo, checkout.HeadSha, batch, full, stats, ct);
                    batch.Clear();
                    batchBytes = 0;
                    await progress.ReportAsync(10 + (int)(70.0 * processed / Math.Max(1, toProcess.Count)), $"Indexed {processed}/{toProcess.Count} files", ct);
                }
            }
            if (batch.Count > 0) await PersistBatchAsync(repo, checkout.HeadSha, batch, full, stats, ct);

            // ---- graph hygiene + cross-repository links
            await progress.ReportAsync(82, "Linking repositories", ct);
            await graph.EnsureRepositoryNodeAsync(repo, ct);
            await graph.CleanupAsync(workspaceId, repoId, runStart.AddMinutes(-1), ct);

            // ---- profile + counters; the commit pointer moves only now that everything is persisted
            await progress.ReportAsync(86, "Building repository profile", ct);
            db.ChangeTracker.Clear();
            var tracked = await db.Repositories.FirstAsync(r => r.Id == repoId, ct);
            tracked.Profile = await profiles.BuildAsync(tracked, hints, incremental: !full, ct);
            tracked.FileCount = await db.SourceFiles.CountAsync(f => f.RepositoryId == repoId, ct);
            tracked.SymbolCount = await db.CodeSymbols.CountAsync(s => s.RepositoryId == repoId, ct);
            tracked.LastIndexedCommit = checkout.HeadSha;
            tracked.LastIndexedAt = DateTimeOffset.UtcNow;
            tracked.LastSyncedAt = DateTimeOffset.UtcNow;
            tracked.Status = RepositoryStatus.Ready;
            tracked.LastError = null;
            await db.SaveChangesAsync(ct);
            repo = tracked;
            await events.RepositoryUpdatedAsync(repo, "indexed", ct);

            // resolver reads ProvidesPackages from profiles, so it runs after the profile is saved
            try { stats.CrossRepoLinks = await resolver.ResolveAsync(workspaceId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Cross-repository resolution failed for workspace {Workspace}", workspaceId); }
            stats.Edges = await graph.CountRepositoryEdgesAsync(workspaceId, repoId, ct);

            // ---- optional stages
            await progress.ReportAsync(90, "Embedding symbols", ct);
            stats.Embedded = await EmbedSafelyAsync(repo, progress, stats, ct);
            await progress.ReportAsync(96, "Extracting knowledge", ct);
            stats.KnowledgeUpdated = await LearnSafelyAsync(repo, checkout, stats.FromCommit, full, ct);

            stats.DurationMs = sw.ElapsedMilliseconds;
            var message = $"{(full ? "Full" : "Incremental")} index of {repo.Name} at {Short(checkout.HeadSha)}: {stats.FilesChanged} files changed, {stats.FilesDeleted} deleted, {stats.Symbols} symbols, {stats.Edges} edges";
            logger.LogInformation("{Message} in {Duration} ms", message, stats.DurationMs);
            return new JobResult(true, message, stats);
        }
        catch (OperationCanceledException)
        {
            await MutateAsync(repoId, r => r.Status = r.LastIndexedCommit is null ? RepositoryStatus.Pending : RepositoryStatus.Ready, "cancelled", CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Indexing {Repository} failed", repo.Name);
            var error = ex is GitCommandException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
            await MutateAsync(repoId, r => { r.Status = RepositoryStatus.Error; r.LastError = error.Length > 2000 ? error[..2000] : error; }, "error", CancellationToken.None);
            throw;
        }
    }

    // ------------------------------------------------------------------ per-file work

    private async Task<PreparedFile?> PrepareAsync(string root, string path, IndexingPolicy policy, string? previousHash, IndexStats stats, CancellationToken ct)
    {
        var rootFull = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(rootFull, path));
        if (!full.StartsWith(rootFull, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) { stats.FilesSkipped++; return null; }
        var info = new FileInfo(full);
        if (!info.Exists || info.LinkTarget != null) { stats.FilesSkipped++; return null; }
        if (info.Length > Math.Max(1, policy.MaxFileSizeKb) * 1024L) { stats.FilesSkipped++; return null; }

        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(full, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { stats.FilesSkipped++; return null; }
        if (LanguageDetector.LooksBinary(bytes)) { stats.FilesSkipped++; return null; }

        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (previousHash == hash) { stats.FilesUnchanged++; return null; }
        var language = detector.Detect(path);
        if (language is null) { stats.FilesSkipped++; return null; }

        string content;
        using (var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            content = await reader.ReadToEndAsync(ct);
        if (content.Contains('\0')) content = content.Replace("\0", "");

        var redacted = false;
        if (policy.SecretDetection)
        {
            var scan = secrets.Scan(path, content);
            if (scan.Findings.Count > 0)
            {
                content = scan.RedactedContent;
                redacted = true;
                stats.SecretsRedacted += scan.Findings.Count;
            }
        }
        var analysis = pipeline.Analyze(new SourceDocument(path, language, content));
        var lineCount = content.Length == 0 ? 0 : content.Count(c => c == '\n') + (content.EndsWith('\n') ? 0 : 1);
        return new PreparedFile(path, language, hash, bytes.LongLength, lineCount, redacted, analysis);
    }

    private async Task PersistBatchAsync(Repository repo, string commitSha, List<PreparedFile> batch, bool full, IndexStats stats, CancellationToken ct)
    {
        if (batch.Count == 0) return;
        var paths = batch.Select(b => b.Path).ToList();

        // 1) graph first — see class remarks on crash ordering
        if (!full) await graph.DeleteRepositoryEdgesAsync(repo.WorkspaceId, repo.Id, paths, ct);
        var facts = batch.SelectMany(b => b.Analysis.Facts.Select(f => (b.Path, f))).ToList();
        await graph.WriteFactsAsync(repo.WorkspaceId, repo, facts, ct);

        // 2) files + symbols atomically
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var existing = await db.SourceFiles.Where(f => f.RepositoryId == repo.Id && paths.Contains(f.Path)).ToDictionaryAsync(f => f.Path, StringComparer.Ordinal, ct);
            if (existing.Count > 0)
            {
                var fileIds = existing.Values.Select(f => f.Id).ToList();
                await db.CodeSymbols.Where(s => fileIds.Contains(s.FileId)).ExecuteDeleteAsync(ct);
            }
            var now = DateTimeOffset.UtcNow;
            foreach (var p in batch)
            {
                if (!existing.TryGetValue(p.Path, out var file))
                {
                    file = new SourceFile { WorkspaceId = repo.WorkspaceId, RepositoryId = repo.Id, Path = p.Path };
                    db.SourceFiles.Add(file);
                }
                file.Language = p.Language;
                file.ContentHash = p.Hash;
                file.SizeBytes = p.Size;
                file.LineCount = p.LineCount;
                file.CommitSha = commitSha;
                file.SecretsRedacted = p.Redacted;
                file.IndexedAt = now;
                foreach (var s in p.Analysis.Symbols.Take(MaxSymbolsPerFile))
                    db.CodeSymbols.Add(ToEntity(repo, file, p, s, commitSha, now));
                stats.Symbols += Math.Min(p.Analysis.Symbols.Count, MaxSymbolsPerFile);
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            db.ChangeTracker.Clear();
        });
        stats.FilesChanged += batch.Count;
    }

    private static CodeSymbol ToEntity(Repository repo, SourceFile file, PreparedFile p, ExtractedSymbol s, string commitSha, DateTimeOffset now) => new()
    {
        WorkspaceId = repo.WorkspaceId,
        RepositoryId = repo.Id,
        FileId = file.Id,
        FilePath = p.Path,
        Language = p.Language,
        Kind = s.Kind,
        Name = Trunc(s.Name, 400),
        FullyQualifiedName = Trunc(s.FullyQualifiedName, 1000),
        Signature = s.Signature is null ? null : Trunc(s.Signature, 2000),
        ParentName = s.ParentName is null ? null : Trunc(s.ParentName, 1000),
        StartLine = Math.Max(1, s.StartLine),
        EndLine = Math.Max(Math.Max(1, s.StartLine), s.EndLine),
        Content = AnalysisKit.Cap(s.Content, AnalysisKit.MaxContentChars + 1024),
        DocComment = s.DocComment is null ? null : Trunc(s.DocComment, 4000),
        Metadata = s.Metadata ?? [],
        CommitSha = commitSha,
        IndexedAt = now,
    };

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max];
    private static string Short(string sha) => GitService.IsLocalSha(sha) ? sha[..Math.Min(18, sha.Length)] : sha[..Math.Min(10, sha.Length)];

    // ------------------------------------------------------------------ optional stages

    private async Task<int> EmbedSafelyAsync(Repository repo, IJobProgress progress, IndexStats stats, CancellationToken ct)
    {
        if (!embeddings.IsAvailable) return 0;
        try
        {
            return await embeddings.EmbedSymbolsAsync(repo.WorkspaceId, repo.Id,
                (done, total) => progress.ReportAsync(90 + (int)(6.0 * done / Math.Max(1, total)), $"Embedded {done}/{total} symbols", ct), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            stats.EmbeddingDeferred = true;
            logger.LogWarning("Embedding failed for {Repository}; a backfill job will retry: {Error}", repo.Name, ex.Message);
            try { await jobs.EnqueueAsync(repo.WorkspaceId, null, JobKind.EmbedBackfill, JobTrigger.System, JobKeys.Embed(repo.WorkspaceId), DateTimeOffset.UtcNow.AddMinutes(5), ct); }
            catch (Exception enqueueEx) when (enqueueEx is not OperationCanceledException) { logger.LogDebug(enqueueEx, "Could not enqueue embed backfill"); }
            return 0;
        }
    }

    private async Task<int> LearnSafelyAsync(Repository repo, CheckoutInfo checkout, string? fromCommit, bool full, CancellationToken ct)
    {
        var total = 0;
        var extraction = services.GetService<IKnowledgeExtractionService>();
        if (extraction != null)
        {
            try { total += await extraction.ExtractForRepositoryAsync(repo.Id, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogWarning(ex, "Knowledge extraction failed for {Repository}", repo.Name); }

            if (!full && fromCommit != null && !GitService.IsLocalSha(checkout.HeadSha))
            {
                try
                {
                    var commits = await git.GetCommitsAsync(checkout.LocalPath, fromCommit, checkout.HeadSha, 200, ct);
                    if (commits.Count > 0) total += await extraction.LearnFromCommitsAsync(repo.Id, commits, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { logger.LogWarning(ex, "Learning from commits failed for {Repository}", repo.Name); }
            }
        }
        try
        {
            await jobs.EnqueueAsync(repo.WorkspaceId, null, JobKind.Reevaluate, JobTrigger.System, JobKeys.Reevaluate(repo.WorkspaceId), null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { logger.LogWarning(ex, "Could not enqueue re-evaluation for workspace {Workspace}", repo.WorkspaceId); }
        return total;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Loads a fresh tracked copy (the change tracker is cleared between batches), mutates, saves, publishes.</summary>
    private async Task<Repository?> MutateAsync(Guid repositoryId, Action<Repository> mutate, string action, CancellationToken ct)
    {
        try
        {
            db.ChangeTracker.Clear();
            var r = await db.Repositories.FirstOrDefaultAsync(x => x.Id == repositoryId, ct);
            if (r is null) return null;
            mutate(r);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            await events.RepositoryUpdatedAsync(r, action, ct);
            return r;
        }
        catch (Exception ex) when (ct == CancellationToken.None && ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not update repository {Repository} status", repositoryId);
            return null;
        }
    }

    private async Task SetJobCommitsAsync(Guid jobId, string? from, string to, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("UPDATE jobs SET from_commit = @f, to_commit = @t WHERE id = @id", conn);
        cmd.Parameters.Add(new NpgsqlParameter("f", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)from ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter<string>("t", to));
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("id", jobId));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
