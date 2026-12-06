# Operations

Day-2 operations for a Docker Compose installation. Commands assume the repository root as working directory. For
the production override, add `-f docker-compose.yml -f docker-compose.prod.yml` to `docker compose` commands (the
scripts accept `COMPOSE_FILES` / `-ComposeFiles` / `--prod` as shown).

## What holds state

| Volume | Contents | Backup? |
|---|---|---|
| `postgres-data` | Everything: workspaces, users, repositories, code index, vectors, graph, knowledge and its history, jobs, settings, encrypted credentials, ASP.NET Core Data Protection keys, audit log | **Yes** |
| `colony-data` | Clone cache for remote repositories (`/data/repos`) | No, re-cloned automatically |
| `ollama-data` | Downloaded Ollama models | No, re-pulled |
| `caddy-data` | TLS certificates and ACME account | Optional (re-issued automatically, subject to rate limits) |

Because the Data Protection keys live in the database, a database backup restores encrypted credentials (Git tokens,
AI keys) together with everything else. Treat backups as sensitive: they also contain source excerpts.

## Backup

```bash
./scripts/backup.sh                                   # -> backups/contextcolony-<UTC timestamp>.dump
COMPOSE_FILES="docker-compose.yml docker-compose.prod.yml" ./scripts/backup.sh
```

```powershell
scripts\backup.ps1
scripts\backup.ps1 -ComposeFiles docker-compose.yml,docker-compose.prod.yml
```

Backups use `pg_dump -Fc` (compressed custom format) inside the `postgres` container and can be taken while the
platform is running.

Manual equivalent:

```bash
docker compose exec -T postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc' > colony.dump
```

### Scheduled backups (cron)

```cron
# daily at 03:00, keep 14 days
0 3 * * * cd /opt/contextcolony && COMPOSE_FILES="docker-compose.yml docker-compose.prod.yml" ./scripts/backup.sh >> backups/backup.log 2>&1 && find backups -name '*.dump' -mtime +14 -delete
```

On Windows use Task Scheduler with `powershell -File C:\path\to\contextcolony\scripts\backup.ps1`.
Copy backups off the host (object storage, another machine), ideally encrypted.

## Restore

```bash
./scripts/restore.sh backups/contextcolony-20260101T030000Z.dump          # asks for confirmation
./scripts/restore.sh backups/contextcolony-20260101T030000Z.dump --yes
```

```powershell
scripts\restore.ps1 -File backups\contextcolony-20260101T030000Z.dump
```

The script stops the application containers, restores with `pg_restore --clean --if-exists` (replacing current
data) and starts the application again; pending migrations are then applied automatically, so a backup from an
older version can be restored into a newer one. Restoring a backup from a *newer* version into an older image is
not supported.

Manual equivalent:

```bash
docker compose stop contextcolony
docker compose exec -T postgres sh -c 'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean --if-exists --no-owner' < colony.dump
docker compose up -d contextcolony
```

## Upgrades

```bash
./scripts/upgrade.sh            # local: backup, git pull (if a checkout), rebuild, restart, smoke test
./scripts/upgrade.sh --prod     # same with the production override
./scripts/upgrade.sh --skip-backup
```

- With `CONTEXTCOLONY_IMAGE=contextcolony:local` the script pulls the latest source (fast-forward only) and rebuilds.
- With a published image (`ghcr.io/manuelmj123/contextcolony:<version>`), first change the tag in `.env`, then run the
  script; it pulls the image and recreates the containers.
- Read [CHANGELOG.md](../CHANGELOG.md) before upgrading across minor versions.

Manual equivalent: `docker compose pull && docker compose up -d` (or `up -d --build` when building from source).

### Database migrations

Migrations are applied automatically by the API at startup (it retries while PostgreSQL starts). Dedicated workers
wait for the API to be healthy. To roll back, restore the backup taken before the upgrade and run the previous image
version.

## Health checks

| Endpoint | Meaning | Used by |
|---|---|---|
| `GET /health/live` | Process is up | Image `HEALTHCHECK` |
| `GET /health/ready` | Process is up and the database is reachable | Compose healthcheck, load balancers, `scripts/smoke-test.sh` |

`./scripts/smoke-test.sh [base-url]` checks both, `/api/setup/status`, the dashboard and that `/mcp` rejects
anonymous requests (or, with `CONTEXTCOLONY_API_KEY` set, accepts an MCP `initialize`).

## Observability

- **Logs:** structured logs (Serilog) to stdout. `docker compose logs -f contextcolony`. Control verbosity with
  `LOG_LEVEL`. The production override rotates JSON log files (5 x 20 MB per container).
- **Traces and metrics:** OpenTelemetry (ASP.NET Core, HTTP client and Npgsql instrumentation). Set
  `OTEL_EXPORTER_OTLP_ENDPOINT` (for example an OpenTelemetry Collector, Grafana Alloy, Jaeger or an APM vendor's
  OTLP endpoint) to export; the service name is `contextcolony`.
- **Dashboard:** the Overview page shows indexing health and freshness, job history, retrieval activity, AI token
  usage and cost against the monthly budget. Jobs (with errors and attempts) are listed per repository.
- **Audit log:** workspace **Settings**, **Audit** (also `GET /api/workspaces/{ws}/audit`).

## Data retention

Configured per workspace (dashboard, workspace settings):

- **Telemetry retention** (default 90 days): MCP tool invocation history and usage statistics.
- **Rejected knowledge retention** (default 180 days).

Retention is applied by the scheduled consolidation job. Knowledge revisions of active entries are kept as decision
history. Removing a repository removes its indexed files, symbols and graph facts.

## Rotating the PostgreSQL password

`POSTGRES_PASSWORD` is only applied when the database volume is first created. To change it later:

```bash
docker compose exec postgres sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -c "ALTER USER \"$POSTGRES_USER\" WITH PASSWORD '"'"'NewPasswordLettersDigits'"'"';"'
# then set POSTGRES_PASSWORD=NewPasswordLettersDigits in .env and recreate the app containers:
docker compose up -d
```

## Rotating credentials and keys

- **Agent keys:** create a new agent key, update the agent configuration, then revoke the old one.
- **Git tokens / AI keys:** replace them in **Settings**, **Credentials** or in the repository settings.
- **Webhook secrets:** regenerate on the repository page and update the Git host.

## Scaling

See [deployment.md](deployment.md#scaling-background-work):
`docker compose --profile scale up -d --scale worker=2`, optionally with `WORKERS_ENABLED=false`.
Tune `POSTGRES_MAX_POOL_SIZE` so that (API + workers) x pool size stays below PostgreSQL's `max_connections`
(100 by default).

## Resetting a local installation

```bash
docker compose down -v      # deletes ALL data volumes
```
