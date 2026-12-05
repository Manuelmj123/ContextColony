using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ContextColony.Infrastructure.Indexing.Jobs;

/// <summary>
/// Polling fallback for repositories without webhooks: every minute, enqueue an IncrementalIndex for each repository
/// with <c>Policy.AutoSync</c> whose last sync is older than <c>Policy.SyncIntervalMinutes</c>. Thanks to the queue's
/// idempotency key (<c>index:{repoId}</c>) this can never pile up duplicate jobs, and an incremental run on an
/// unchanged HEAD is a cheap no-op.
/// </summary>
public sealed class RepositorySyncScheduler(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<RepositorySyncScheduler> logger) : BackgroundService
{
    private readonly TimeSpan _interval = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Workers:SyncSchedulerIntervalSeconds", 60), 10, 3600));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // give migrations/startup a moment
        try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); } catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(_interval);
        do
        {
            try { await TickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("Repository sync scheduler tick failed: {Error}", ex.Message); }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }

    public async Task<int> TickAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ColonyDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        var repos = await db.Repositories.AsNoTracking()
            .Where(r => r.Status != RepositoryStatus.Syncing && r.Status != RepositoryStatus.Indexing && r.Status != RepositoryStatus.Pending)
            .Select(r => new { r.Id, r.WorkspaceId, r.Policy, r.LastSyncedAt, r.CreatedAt })
            .ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var enqueued = 0;
        foreach (var r in repos)
        {
            if (r.Policy is null || !r.Policy.AutoSync) continue;
            var interval = TimeSpan.FromMinutes(Math.Max(1, r.Policy.SyncIntervalMinutes));
            if ((r.LastSyncedAt ?? r.CreatedAt) + interval > now) continue;
            await queue.EnqueueAsync(r.WorkspaceId, r.Id, JobKind.IncrementalIndex, JobTrigger.Schedule, JobKeys.Index(r.Id), null, ct);
            enqueued++;
        }
        if (enqueued > 0) logger.LogInformation("Scheduled {Count} repository sync(s)", enqueued);
        return enqueued;
    }
}
