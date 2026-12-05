using ContextColony.Application.Indexing;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;

namespace ContextColony.Infrastructure.Indexing.Pipeline;

/// <summary>Re-analyzes every file of the repository and rebuilds its graph edges from scratch.</summary>
public sealed class FullIndexJobHandler(RepositoryIndexer indexer) : IJobHandler
{
    public JobKind Kind => JobKind.FullIndex;
    public Task<JobResult> ExecuteAsync(IndexingJob job, IJobProgress progress, CancellationToken ct) => indexer.RunAsync(job, forceFull: true, progress, ct);
}

/// <summary>Indexes only what changed since <c>LastIndexedCommit</c> (git diff, or content hashes for plain folders); falls back to full when history is unavailable.</summary>
public sealed class IncrementalIndexJobHandler(RepositoryIndexer indexer) : IJobHandler
{
    public JobKind Kind => JobKind.IncrementalIndex;
    public Task<JobResult> ExecuteAsync(IndexingJob job, IJobProgress progress, CancellationToken ct) => indexer.RunAsync(job, forceFull: false, progress, ct);
}

/// <summary>
/// Embeds every symbol and knowledge entry whose vector is missing or was produced by a model other than the active one
/// (e.g. after switching from the builtin model to Ollama/OpenAI). Scoped to a repository when the job has one.
/// </summary>
public sealed class EmbedBackfillJobHandler(EmbeddingIndexer embeddings) : IJobHandler
{
    public JobKind Kind => JobKind.EmbedBackfill;

    public async Task<JobResult> ExecuteAsync(IndexingJob job, IJobProgress progress, CancellationToken ct)
    {
        if (!embeddings.IsAvailable) return new JobResult(true, "No embedding service is configured; nothing to do.");
        await progress.ReportAsync(2, "Embedding code symbols", ct);
        var symbols = await embeddings.EmbedSymbolsAsync(job.WorkspaceId, job.RepositoryId,
            (done, total) => progress.ReportAsync(2 + (int)(78.0 * done / Math.Max(1, total)), $"Embedded {done}/{total} symbols", ct), ct);
        await progress.ReportAsync(80, "Embedding knowledge entries", ct);
        var knowledge = await embeddings.EmbedKnowledgeAsync(job.WorkspaceId, ct);
        return new JobResult(true, $"Embedded {symbols} symbols and {knowledge} knowledge entries", new { symbols, knowledge });
    }
}
