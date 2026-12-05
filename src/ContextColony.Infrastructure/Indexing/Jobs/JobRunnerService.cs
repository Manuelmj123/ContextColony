using System.Text.Json;
using ContextColony.Application.Abstractions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Indexing.Pipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace ContextColony.Infrastructure.Indexing.Jobs;

/// <summary>
/// Background job runner over the Postgres queue. Why Postgres and not a broker: the database is already a hard
/// dependency, and <c>SELECT … FOR UPDATE SKIP LOCKED</c> gives exactly-one-claimer semantics across any number of
/// Api/Worker processes with zero extra infrastructure.
/// <list type="bullet">
/// <item><b>Leases, not locks</b>: a claimed job gets <c>locked_until = now() + lease</c>; a heartbeat extends it. If a process
/// dies, the lease expires and <see cref="RecoverStaleAsync"/> requeues the job (or fails it after <c>max_attempts</c>).</item>
/// <item><b>Retries with exponential backoff</b> for exceptions; a handler returning <c>Success=false</c> is a deliberate, final failure.</item>
/// <item><b>Cancellation</b>: <c>CancelAsync</c> flips the row to Cancelled; heartbeats and progress reports notice and cancel the handler's token.</item>
/// <item><b>Graceful shutdown</b>: interrupted jobs are returned to the queue without consuming an attempt.</item>
/// <item>Only kinds with a registered <see cref="IJobHandler"/> are claimed, so a process never steals work it cannot do.</item>
/// </list>
/// Config: <c>Workers:Concurrency</c> (default 2), <c>Workers:PollIntervalMs</c> (default 1500), <c>Workers:LeaseMinutes</c> (default 10).
/// </summary>
public sealed class JobRunnerService(
    IServiceScopeFactory scopes,
    NpgsqlDataSource dataSource,
    JobSignal signal,
    IConfiguration configuration,
    ILogger<JobRunnerService> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private readonly string _workerId = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid().ToString("N")[..8]}";
    private readonly int _concurrency = Math.Clamp(configuration.GetValue("Workers:Concurrency", 2), 1, 64);
    private readonly TimeSpan _poll = TimeSpan.FromMilliseconds(Math.Clamp(configuration.GetValue("Workers:PollIntervalMs", 1500), 100, 60_000));
    private readonly TimeSpan _lease = TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("Workers:LeaseMinutes", 10), 1, 240));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        logger.LogInformation("Job runner {Worker} started (concurrency {Concurrency}, poll {Poll} ms)", _workerId, _concurrency, _poll.TotalMilliseconds);
        var running = new List<Task>();
        int[]? kinds = null;
        var lastRecovery = DateTimeOffset.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                kinds ??= ResolveKinds();
                if (DateTimeOffset.UtcNow - lastRecovery > TimeSpan.FromSeconds(30))
                {
                    await RecoverStaleAsync(stoppingToken);
                    lastRecovery = DateTimeOffset.UtcNow;
                }
                running.RemoveAll(t => t.IsCompleted);
                while (running.Count < _concurrency && !stoppingToken.IsCancellationRequested)
                {
                    var job = await ClaimAsync(kinds, stoppingToken);
                    if (job is null) break;
                    running.Add(Task.Run(() => RunJobAsync(job, stoppingToken), CancellationToken.None));
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // database restarting, migrations not yet applied, ... keep the loop alive
                logger.LogWarning("Job runner loop error: {Error}", ex.Message);
                kinds = null;
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
            }
            await signal.WaitAsync(_poll, stoppingToken);
        }

        // let in-flight jobs observe the stop token and requeue themselves
        try { await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(25)); }
        catch (Exception) { /* jobs log their own outcome */ }
        logger.LogInformation("Job runner {Worker} stopped", _workerId);
    }

    private int[] ResolveKinds()
    {
        using var scope = scopes.CreateScope();
        var kinds = scope.ServiceProvider.GetServices<IJobHandler>().Select(h => (int)h.Kind).Distinct().ToArray();
        logger.LogInformation("Job runner handles: {Kinds}", string.Join(", ", kinds.Select(k => (JobKind)k)));
        return kinds;
    }

    private async Task<IndexingJob?> ClaimAsync(int[] kinds, CancellationToken ct)
    {
        if (kinds.Length == 0) return null;
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand($"""
            UPDATE jobs SET status = 1, locked_by = @w, locked_until = now() + make_interval(secs => @lease),
                            attempts = attempts + 1, started_at = now(), completed_at = NULL, message = 'Running'
            WHERE id = (
                SELECT id FROM jobs
                WHERE status = 0 AND run_after <= now() AND kind = ANY(@kinds)
                ORDER BY created_at
                FOR UPDATE SKIP LOCKED
                LIMIT 1)
            RETURNING {JobRows.Columns}
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter<string>("w", _workerId));
        cmd.Parameters.Add(new NpgsqlParameter<double>("lease", _lease.TotalSeconds));
        cmd.Parameters.Add(new NpgsqlParameter<int[]>("kinds", kinds));
        var rows = await JobRows.QueryAsync(cmd, ct);
        return rows.FirstOrDefault();
    }

    private async Task RunJobAsync(IndexingJob job, CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var events = scope.ServiceProvider.GetRequiredService<IndexingEvents>();
        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var heartbeatCts = new CancellationTokenSource();
        var heartbeat = HeartbeatAsync(job, jobCts, heartbeatCts.Token);
        await events.PublishAsync(job.WorkspaceId, ColonyEvents.JobUpdated, JobRows.Payload(job), CancellationToken.None);
        logger.LogInformation("Job {Job} {Kind} started (attempt {Attempt}/{Max})", job.Id, job.Kind, job.Attempts, job.MaxAttempts);
        try
        {
            var handler = scope.ServiceProvider.GetServices<IJobHandler>().FirstOrDefault(h => h.Kind == job.Kind);
            if (handler is null)
            {
                await FinishAsync(job, JobStatus.Failed, null, $"No handler registered for {job.Kind}.", null, CancellationToken.None);
                return;
            }
            var progress = new JobProgress(job, _workerId, dataSource, events, jobCts);
            var result = await handler.ExecuteAsync(job, progress, jobCts.Token);
            var stats = result.Stats is null ? null : JsonSerializer.Serialize(result.Stats, Json);
            if (result.Success) await FinishAsync(job, JobStatus.Succeeded, result.Message ?? "Completed", null, stats, CancellationToken.None);
            else await FinishAsync(job, JobStatus.Failed, result.Message, result.Message ?? "Failed", stats, CancellationToken.None);
            logger.LogInformation("Job {Job} {Kind} {Outcome}: {Message}", job.Id, job.Kind, result.Success ? "succeeded" : "failed", result.Message);
        }
        catch (OperationCanceledException) when (jobCts.IsCancellationRequested)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                await RequeueAsync(job, "Interrupted by shutdown; will resume", null, TimeSpan.Zero, refundAttempt: true);
                logger.LogInformation("Job {Job} requeued due to shutdown", job.Id);
            }
            else
            {
                await MarkCancelledAsync(job);
                logger.LogInformation("Job {Job} cancelled", job.Id);
            }
        }
        catch (Exception ex)
        {
            var error = $"{ex.GetType().Name}: {ex.Message}";
            if (job.Attempts < job.MaxAttempts)
            {
                var delay = TimeSpan.FromSeconds(Math.Min(3600, 30 * Math.Pow(4, job.Attempts - 1)));
                await RequeueAsync(job, $"Attempt {job.Attempts} failed; retrying in {delay.TotalSeconds:0}s", error, delay, refundAttempt: false);
                logger.LogWarning("Job {Job} {Kind} attempt {Attempt} failed, retrying in {Delay}: {Error}", job.Id, job.Kind, job.Attempts, delay, error);
            }
            else
            {
                await FinishAsync(job, JobStatus.Failed, "Failed", error, null, CancellationToken.None);
                logger.LogError(ex, "Job {Job} {Kind} failed permanently", job.Id, job.Kind);
            }
        }
        finally
        {
            await heartbeatCts.CancelAsync();
            try { await heartbeat; } catch (OperationCanceledException) { }
            await PublishCurrentAsync(job.Id, events);
            signal.Notify();
        }
    }

    /// <summary>Extends the lease periodically; cancels the handler if the job was cancelled or the lease was taken over.</summary>
    private async Task HeartbeatAsync(IndexingJob job, CancellationTokenSource jobCts, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(5, _lease.TotalSeconds / 4));
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(interval, ct);
            try
            {
                await using var conn = await dataSource.OpenConnectionAsync(ct);
                await using var cmd = new NpgsqlCommand("UPDATE jobs SET locked_until = now() + make_interval(secs => @lease) WHERE id = @id AND status = 1 AND locked_by = @w", conn);
                cmd.Parameters.Add(new NpgsqlParameter<double>("lease", _lease.TotalSeconds));
                cmd.Parameters.Add(new NpgsqlParameter<Guid>("id", job.Id));
                cmd.Parameters.Add(new NpgsqlParameter<string>("w", _workerId));
                if (await cmd.ExecuteNonQueryAsync(ct) == 0)
                {
                    logger.LogInformation("Job {Job} is no longer running under this worker (cancelled or lease lost); aborting", job.Id);
                    await jobCts.CancelAsync();
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning("Heartbeat for job {Job} failed: {Error}", job.Id, ex.Message); }
        }
    }

    private async Task FinishAsync(IndexingJob job, JobStatus status, string? message, string? error, string? stats, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE jobs SET status = @s, progress = CASE WHEN @s = 2 THEN 100 ELSE progress END, message = @m, error = @e,
                            stats = COALESCE(@stats, stats), completed_at = now(), locked_by = NULL, locked_until = NULL
            WHERE id = @id AND status = 1 AND locked_by = @w
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter<int>("s", (int)status));
        cmd.Parameters.Add(new NpgsqlParameter("m", NpgsqlDbType.Text) { Value = (object?)Trunc(message, 1000) ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Text) { Value = (object?)Trunc(error, 4000) ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("stats", NpgsqlDbType.Jsonb) { Value = (object?)stats ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("id", job.Id));
        cmd.Parameters.Add(new NpgsqlParameter<string>("w", _workerId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task RequeueAsync(IndexingJob job, string message, string? error, TimeSpan delay, bool refundAttempt)
    {
        await using var conn = await dataSource.OpenConnectionAsync(CancellationToken.None);
        await using var cmd = new NpgsqlCommand("""
            UPDATE jobs SET status = 0, locked_by = NULL, locked_until = NULL, message = @m, error = COALESCE(@e, error),
                            run_after = now() + make_interval(secs => @delay), attempts = GREATEST(0, attempts - @refund)
            WHERE id = @id AND status = 1 AND locked_by = @w
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter<string>("m", message));
        cmd.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Text) { Value = (object?)Trunc(error, 4000) ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter<double>("delay", delay.TotalSeconds));
        cmd.Parameters.Add(new NpgsqlParameter<int>("refund", refundAttempt ? 1 : 0));
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("id", job.Id));
        cmd.Parameters.Add(new NpgsqlParameter<string>("w", _workerId));
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private async Task MarkCancelledAsync(IndexingJob job)
    {
        await using var conn = await dataSource.OpenConnectionAsync(CancellationToken.None);
        await using var cmd = new NpgsqlCommand("""
            UPDATE jobs SET status = 4, completed_at = COALESCE(completed_at, now()), locked_by = NULL, locked_until = NULL,
                            message = CASE WHEN status = 4 THEN message ELSE 'Cancelled (lease lost)' END
            WHERE id = @id AND (status = 4 OR (status = 1 AND locked_by = @w))
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("id", job.Id));
        cmd.Parameters.Add(new NpgsqlParameter<string>("w", _workerId));
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private async Task PublishCurrentAsync(Guid jobId, IndexingEvents events)
    {
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(CancellationToken.None);
            await using var cmd = new NpgsqlCommand($"SELECT {JobRows.Columns} FROM jobs WHERE id = @id", conn);
            cmd.Parameters.Add(new NpgsqlParameter<Guid>("id", jobId));
            var rows = await JobRows.QueryAsync(cmd, CancellationToken.None);
            if (rows.Count == 1) await events.PublishAsync(rows[0].WorkspaceId, ColonyEvents.JobUpdated, JobRows.Payload(rows[0]), CancellationToken.None);
        }
        catch (Exception ex) { logger.LogDebug(ex, "Could not publish final state of job {Job}", jobId); }
    }

    /// <summary>Requeues (or fails) Running jobs whose lease expired — their worker crashed or was killed.</summary>
    private async Task RecoverStaleAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand($"""
            UPDATE jobs SET
                status = CASE WHEN attempts < max_attempts THEN 0 ELSE 3 END,
                completed_at = CASE WHEN attempts < max_attempts THEN NULL ELSE now() END,
                run_after = now(),
                locked_by = NULL, locked_until = NULL,
                message = CASE WHEN attempts < max_attempts THEN 'Requeued: worker stopped responding' ELSE 'Failed: worker stopped responding' END,
                error = CASE WHEN attempts < max_attempts THEN error ELSE COALESCE(error || E'\n', '') || 'Worker lease expired after ' || attempts || ' attempt(s).' END
            WHERE status = 1 AND locked_until < now()
            RETURNING {JobRows.Columns}
            """, conn);
        var recovered = await JobRows.QueryAsync(cmd, ct);
        if (recovered.Count == 0) return;
        logger.LogWarning("Recovered {Count} stale job(s)", recovered.Count);
        var failedRepos = recovered.Where(j => j.Status == JobStatus.Failed && j.RepositoryId != null).Select(j => j.RepositoryId!.Value).ToArray();
        if (failedRepos.Length > 0)
        {
            await using var repoCmd = new NpgsqlCommand("UPDATE repositories SET status = 4, last_error = 'Indexing worker stopped responding' WHERE id = ANY(@ids) AND status IN (1, 2)", conn);
            repoCmd.Parameters.Add(new NpgsqlParameter<Guid[]>("ids", failedRepos));
            await repoCmd.ExecuteNonQueryAsync(ct);
        }
        await using var scope = scopes.CreateAsyncScope();
        var events = scope.ServiceProvider.GetRequiredService<IndexingEvents>();
        foreach (var j in recovered) await events.PublishAsync(j.WorkspaceId, ColonyEvents.JobUpdated, JobRows.Payload(j), ct);
        signal.Notify();
    }

    private static string? Trunc(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
