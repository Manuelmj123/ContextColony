using ContextColony.Application.Abstractions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Indexing.Pipeline;
using Npgsql;
using NpgsqlTypes;

namespace ContextColony.Infrastructure.Indexing.Jobs;

/// <summary>In-process wake-up signal so a job enqueued by the API is picked up immediately instead of at the next poll.</summary>
public sealed class JobSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        try { if (_signal.CurrentCount == 0) _signal.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        try { await _signal.WaitAsync(timeout, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}

/// <summary>Row mapping + event payloads for the <c>jobs</c> table (raw SQL keeps claim/heartbeat semantics explicit).</summary>
public static class JobRows
{
    public const string Columns = "id, workspace_id, repository_id, kind, status, trigger, idempotency_key, attempts, max_attempts, progress, message, error, stats, from_commit, to_commit, locked_by, locked_until, run_after, created_at, started_at, completed_at";

    public static IndexingJob Read(NpgsqlDataReader r) => new()
    {
        Id = r.GetGuid(r.GetOrdinal("id")),
        WorkspaceId = r.GetGuid(r.GetOrdinal("workspace_id")),
        RepositoryId = Nullable<Guid>(r, "repository_id"),
        Kind = (JobKind)r.GetInt32(r.GetOrdinal("kind")),
        Status = (JobStatus)r.GetInt32(r.GetOrdinal("status")),
        Trigger = (JobTrigger)r.GetInt32(r.GetOrdinal("trigger")),
        IdempotencyKey = r.GetString(r.GetOrdinal("idempotency_key")),
        Attempts = r.GetInt32(r.GetOrdinal("attempts")),
        MaxAttempts = r.GetInt32(r.GetOrdinal("max_attempts")),
        Progress = r.GetInt32(r.GetOrdinal("progress")),
        Message = Str(r, "message"),
        Error = Str(r, "error"),
        Stats = Str(r, "stats"),
        FromCommit = Str(r, "from_commit"),
        ToCommit = Str(r, "to_commit"),
        LockedBy = Str(r, "locked_by"),
        LockedUntil = Nullable<DateTimeOffset>(r, "locked_until"),
        RunAfter = r.GetFieldValue<DateTimeOffset>(r.GetOrdinal("run_after")),
        CreatedAt = r.GetFieldValue<DateTimeOffset>(r.GetOrdinal("created_at")),
        StartedAt = Nullable<DateTimeOffset>(r, "started_at"),
        CompletedAt = Nullable<DateTimeOffset>(r, "completed_at"),
    };

    private static string? Str(NpgsqlDataReader r, string col) { var i = r.GetOrdinal(col); return r.IsDBNull(i) ? null : r.GetString(i); }
    private static T? Nullable<T>(NpgsqlDataReader r, string col) where T : struct { var i = r.GetOrdinal(col); return r.IsDBNull(i) ? null : r.GetFieldValue<T>(i); }

    /// <summary>JobDto-shaped payload for <see cref="ColonyEvents.JobUpdated"/> (enums become strings in the serializer).</summary>
    public static object Payload(IndexingJob j) => new
    {
        id = j.Id,
        workspaceId = j.WorkspaceId,
        repositoryId = j.RepositoryId,
        kind = j.Kind,
        status = j.Status,
        trigger = j.Trigger,
        progress = j.Progress,
        message = j.Message,
        error = j.Error,
        attempts = j.Attempts,
        createdAt = j.CreatedAt,
        startedAt = j.StartedAt,
        completedAt = j.CompletedAt,
    };

    public static async Task<List<IndexingJob>> QueryAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        var list = new List<IndexingJob>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(Read(r));
        return list;
    }
}

/// <summary>
/// Postgres-backed durable queue. Idempotency is enforced by the database, not by a check-then-insert race:
/// the partial unique index on <c>idempotency_key WHERE status IN (Queued, Running)</c> makes
/// <c>INSERT … ON CONFLICT DO NOTHING</c> atomic, and on conflict the already-active job is returned. So ten webhook
/// deliveries for the same push collapse into one index job.
/// </summary>
public sealed class JobQueue(NpgsqlDataSource dataSource, JobSignal signal, IndexingEvents events) : IJobQueue
{
    public async Task<IndexingJob> EnqueueAsync(Guid workspaceId, Guid? repositoryId, JobKind kind, JobTrigger trigger, string idempotencyKey, DateTimeOffset? runAfter = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey)) idempotencyKey = $"{kind}:{Guid.NewGuid():N}";
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await using var conn = await dataSource.OpenConnectionAsync(ct);
            await using (var insert = new NpgsqlCommand($"""
                INSERT INTO jobs (id, workspace_id, repository_id, kind, status, trigger, idempotency_key, attempts, max_attempts, progress, message, run_after, created_at)
                VALUES (@id, @ws, @repo, @kind, 0, @trigger, @key, 0, 3, 0, 'Queued', @runAfter, now())
                ON CONFLICT (idempotency_key) WHERE status IN (0, 1) DO NOTHING
                RETURNING {JobRows.Columns}
                """, conn))
            {
                insert.Parameters.Add(new NpgsqlParameter<Guid>("id", Guid.NewGuid()));
                insert.Parameters.Add(new NpgsqlParameter<Guid>("ws", workspaceId));
                insert.Parameters.Add(new NpgsqlParameter("repo", NpgsqlDbType.Uuid) { Value = repositoryId.HasValue ? repositoryId.Value : DBNull.Value });
                insert.Parameters.Add(new NpgsqlParameter<int>("kind", (int)kind));
                insert.Parameters.Add(new NpgsqlParameter<int>("trigger", (int)trigger));
                insert.Parameters.Add(new NpgsqlParameter<string>("key", idempotencyKey));
                insert.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("runAfter", (runAfter ?? DateTimeOffset.UtcNow).ToUniversalTime()));
                var created = await JobRows.QueryAsync(insert, ct);
                if (created.Count == 1)
                {
                    signal.Notify();
                    await events.PublishAsync(workspaceId, ColonyEvents.JobUpdated, JobRows.Payload(created[0]), ct);
                    return created[0];
                }
            }
            await using var select = new NpgsqlCommand($"SELECT {JobRows.Columns} FROM jobs WHERE idempotency_key = @key AND status IN (0, 1) LIMIT 1", conn);
            select.Parameters.Add(new NpgsqlParameter<string>("key", idempotencyKey));
            var active = await JobRows.QueryAsync(select, ct);
            if (active.Count == 1) return active[0];
            // the active job finished between INSERT and SELECT — try again
        }
        throw new InvalidOperationException($"Could not enqueue job '{idempotencyKey}' (contention).");
    }

    public async Task<bool> CancelAsync(Guid jobId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand($"""
            UPDATE jobs SET status = 4, completed_at = now(), message = 'Cancelled', locked_until = NULL
            WHERE id = @id AND status IN (0, 1)
            RETURNING {JobRows.Columns}
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("id", jobId));
        var rows = await JobRows.QueryAsync(cmd, ct);
        if (rows.Count == 0) return false;
        // a running job notices at its next progress report / heartbeat and aborts
        await events.PublishAsync(rows[0].WorkspaceId, ColonyEvents.JobUpdated, JobRows.Payload(rows[0]), ct);
        return true;
    }
}
