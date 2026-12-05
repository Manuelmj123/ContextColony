using ContextColony.Application.Abstractions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Indexing.Pipeline;
using Npgsql;

namespace ContextColony.Infrastructure.Indexing.Jobs;

/// <summary>
/// Progress reporter handed to job handlers. Writes are throttled (handlers may report thousands of times) and
/// double as cooperative cancellation points: the UPDATE only matches while the job is still Running and locked by
/// this worker, so a user cancel (status → Cancelled) or a lost lock aborts the handler at its next report.
/// </summary>
public sealed class JobProgress(IndexingJob job, string workerId, NpgsqlDataSource dataSource, IndexingEvents events, CancellationTokenSource jobCts) : IJobProgress
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(900);
    private DateTimeOffset _lastWrite = DateTimeOffset.MinValue;
    private int _lastPercent = -1;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task ReportAsync(int percent, string message, CancellationToken ct = default)
    {
        jobCts.Token.ThrowIfCancellationRequested();
        percent = Math.Clamp(percent, 0, 100);
        var now = DateTimeOffset.UtcNow;
        if (now - _lastWrite < MinInterval && percent < 100 && percent - _lastPercent < 10) return;
        if (!await _gate.WaitAsync(0, ct)) return; // a concurrent report is in flight
        try
        {
            _lastWrite = now;
            _lastPercent = percent;
            await using var conn = await dataSource.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("UPDATE jobs SET progress = @p, message = @m WHERE id = @id AND status = 1 AND locked_by = @w", conn);
            cmd.Parameters.Add(new NpgsqlParameter<int>("p", percent));
            cmd.Parameters.Add(new NpgsqlParameter<string>("m", message.Length > 500 ? message[..500] : message));
            cmd.Parameters.Add(new NpgsqlParameter<Guid>("id", job.Id));
            cmd.Parameters.Add(new NpgsqlParameter<string>("w", workerId));
            if (await cmd.ExecuteNonQueryAsync(ct) == 0)
            {
                await jobCts.CancelAsync();
                throw new OperationCanceledException("Job was cancelled or its lock was lost.", jobCts.Token);
            }
            job.Progress = percent;
            job.Message = message;
            await events.PublishAsync(job.WorkspaceId, ColonyEvents.JobUpdated, JobRows.Payload(job), ct);
        }
        finally
        {
            _gate.Release();
        }
    }
}
