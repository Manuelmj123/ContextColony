using System.Text;
using ContextColony.Application.AI;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pgvector;

namespace ContextColony.Infrastructure.Indexing.Pipeline;

/// <summary>
/// Fills missing embeddings for code symbols and knowledge entries. Each vector is stored with the model id that
/// produced it; anything whose <c>embedding_model</c> differs from the workspace's active model is re-embedded,
/// which makes switching providers a background backfill rather than a migration.
/// Work is chunked by id lists (not "WHERE model != active LIMIT n" loops) so a provider that silently falls back
/// to another model cannot cause an endless loop.
/// </summary>
public sealed class EmbeddingIndexer(ColonyDbContext db, IServiceProvider services, ILogger<EmbeddingIndexer> logger)
{
    private const int MaxSymbolText = 2000;
    private const int MaxKnowledgeText = 4000;

    public bool IsAvailable => services.GetService<IEmbeddingService>() != null;

    public async Task<int> EmbedSymbolsAsync(Guid workspaceId, Guid? repositoryId, Func<int, int, Task>? onProgress, CancellationToken ct)
    {
        var embeddings = services.GetService<IEmbeddingService>();
        if (embeddings is null) return 0;
        var model = await embeddings.GetActiveModelAsync(workspaceId, containsSourceCode: true, ct);
        var batchSize = await BatchSizeAsync(ct);
        var query = db.CodeSymbols.AsNoTracking().Where(s => s.WorkspaceId == workspaceId && (s.EmbeddingModel == null || s.EmbeddingModel != model || s.Embedding == null));
        if (repositoryId != null) query = query.Where(s => s.RepositoryId == repositoryId);
        var ids = await query.OrderBy(s => s.Id).Select(s => s.Id).ToListAsync(ct);
        var done = 0;
        foreach (var chunk in ids.Chunk(batchSize))
        {
            ct.ThrowIfCancellationRequested();
            var symbols = await db.CodeSymbols.Where(s => chunk.Contains(s.Id)).ToListAsync(ct);
            if (symbols.Count == 0) continue;
            var result = await embeddings.EmbedAsync(symbols.Select(SymbolText).ToList(), workspaceId, containsSourceCode: true, ct);
            for (var i = 0; i < symbols.Count && i < result.Vectors.Count; i++)
            {
                symbols[i].Embedding = new Vector(result.Vectors[i]);
                symbols[i].EmbeddingModel = result.Model;
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            done += symbols.Count;
            if (onProgress != null) await onProgress(done, ids.Count);
        }
        if (ids.Count > 0) logger.LogInformation("Embedded {Count} symbols in workspace {Workspace} with {Model}", done, workspaceId, model);
        return done;
    }

    public async Task<int> EmbedKnowledgeAsync(Guid workspaceId, CancellationToken ct)
    {
        var embeddings = services.GetService<IEmbeddingService>();
        if (embeddings is null) return 0;
        var model = await embeddings.GetActiveModelAsync(workspaceId, containsSourceCode: false, ct);
        var batchSize = await BatchSizeAsync(ct);
        var ids = await db.KnowledgeEntries.AsNoTracking()
            .Where(k => k.WorkspaceId == workspaceId && k.Status != KnowledgeStatus.Rejected && k.Status != KnowledgeStatus.Merged
                        && (k.EmbeddingModel == null || k.EmbeddingModel != model || k.Embedding == null))
            .OrderBy(k => k.Id).Select(k => k.Id).ToListAsync(ct);
        var done = 0;
        foreach (var chunk in ids.Chunk(batchSize))
        {
            ct.ThrowIfCancellationRequested();
            var entries = await db.KnowledgeEntries.Where(k => chunk.Contains(k.Id)).ToListAsync(ct);
            if (entries.Count == 0) continue;
            var texts = entries.Select(k => Truncate($"{k.Title}\n{k.Content}", MaxKnowledgeText)).ToList();
            var result = await embeddings.EmbedAsync(texts, workspaceId, containsSourceCode: false, ct);
            for (var i = 0; i < entries.Count && i < result.Vectors.Count; i++)
            {
                entries[i].Embedding = new Vector(result.Vectors[i]);
                entries[i].EmbeddingModel = result.Model;
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            done += entries.Count;
        }
        return done;
    }

    /// <summary>What a symbol "means" for semantic search: kind + qualified name + signature + docs + a slice of the code.</summary>
    public static string SymbolText(CodeSymbol s)
    {
        var sb = new StringBuilder();
        sb.Append(s.Kind).Append(' ').Append(s.FullyQualifiedName).Append('\n');
        if (!string.IsNullOrWhiteSpace(s.Signature)) sb.Append(s.Signature).Append('\n');
        if (!string.IsNullOrWhiteSpace(s.DocComment)) sb.Append(s.DocComment).Append('\n');
        if (!string.IsNullOrWhiteSpace(s.Summary)) sb.Append(s.Summary).Append('\n');
        if (s.Metadata.TryGetValue("route", out var route)) sb.Append("route ").Append(route).Append('\n');
        sb.Append("file ").Append(s.FilePath).Append('\n');
        var remaining = MaxSymbolText - sb.Length;
        if (remaining > 100) sb.Append(Truncate(s.Content, remaining));
        return sb.ToString();
    }

    private async Task<int> BatchSizeAsync(CancellationToken ct)
    {
        var store = services.GetService<IAiSettingsStore>();
        if (store is null) return 64;
        try { return Math.Clamp((await store.GetAsync(ct)).EmbeddingBatchSize, 1, 512); }
        catch (Exception) { return 64; }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
