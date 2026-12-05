using ContextColony.Application.Abstractions;
using ContextColony.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ContextColony.Infrastructure.Indexing.Pipeline;

/// <summary>Best-effort event publishing: a broken event bus must never fail an index or a job.</summary>
public sealed class IndexingEvents(IServiceProvider services, ILogger<IndexingEvents> logger)
{
    public async Task PublishAsync(Guid? workspaceId, string eventType, object payload, CancellationToken ct = default)
    {
        var publisher = services.GetService<IEventPublisher>();
        if (publisher is null) return;
        try
        {
            await publisher.PublishAsync(workspaceId, eventType, payload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to publish {Event}", eventType);
        }
    }

    public Task RepositoryUpdatedAsync(Repository r, string action, CancellationToken ct = default) =>
        PublishAsync(r.WorkspaceId, ColonyEvents.RepositoryUpdated, new
        {
            id = r.Id,
            repositoryId = r.Id,
            name = r.Name,
            status = r.Status,
            action,
            fileCount = r.FileCount,
            symbolCount = r.SymbolCount,
            lastIndexedCommit = r.LastIndexedCommit,
            lastIndexedAt = r.LastIndexedAt,
            lastSyncedAt = r.LastSyncedAt,
            lastError = r.LastError,
        }, ct);
}
