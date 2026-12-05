# 0004. PostgreSQL job queue

- Status: Accepted
- Date: 2026-12-05

## Context

Indexing, embedding backfills, consolidation, reevaluation and summarization run in the background. Jobs
must survive restarts, must not run twice concurrently for the same repository, must be retried after
failures and crashes, must report progress to the dashboard, and must scale from "inside the API process
on a laptop" to "several dedicated workers".

## Decision

Implement the queue as a `jobs` table in PostgreSQL:

- **Idempotency:** each job has an `idempotency_key` (for example `index:{repositoryId}`); a partial unique
  index on `idempotency_key` where status is `Queued` or `Running` prevents duplicates, and enqueueing an
  existing key returns the existing job.
- **Claiming:** runners select due jobs (`run_after <= now()`) with `FOR UPDATE SKIP LOCKED`, mark them
  `Running` with a lease (`locked_by`, `locked_until`) and an attempt counter.
- **Recovery:** jobs whose lease expires are claimable again; failed jobs are retried up to `max_attempts`
  with a delay, then marked `Failed` with the error.
- **Handlers:** one `IJobHandler` per `JobKind`, resolved from dependency injection; handlers must be
  idempotent.
- **Progress and events:** handlers report progress through `IJobProgress`, which updates the row and
  publishes `job.updated` events.
- **Hosting:** the runner is hosted by the API when `Workers:Enabled=true` and by any number of
  `ContextColony.Worker` processes.

## Consequences

- No broker to deploy; jobs are transactional with the data they produce and included in database backups.
- Horizontal scaling is as simple as starting more worker containers.
- Throughput is bounded by database polling, which is ample for indexing workloads (jobs are long and few).
- Polling interval adds a small latency to job start.

## Alternatives considered

- **RabbitMQ / Azure Service Bus / Redis:** more moving parts and a second source of truth.
- **Hangfire / Quartz.NET:** capable, but add their own schemas and abstractions; idempotency keyed by
  domain identity and progress events would still need custom work.
- **In-memory channels only:** lose work on restart and do not scale across processes.
