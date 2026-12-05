# Deployment

The same Docker image runs everywhere: on a laptop, on a single VPS for a team, or on Azure Container Apps.
Deployment is cloud-agnostic; Azure is one supported option, not a requirement.

| Scenario | Use |
|---|---|
| Personal / evaluation | `docker compose up -d` ([getting-started.md](getting-started.md)) |
| Team server on any Docker host | `docker-compose.yml` + `docker-compose.prod.yml` (Caddy, automatic HTTPS) ([deploy/vps/README.md](../deploy/vps/README.md)) |
| Existing reverse proxy | [deploy/nginx/contextcolony.conf](../deploy/nginx/contextcolony.conf) |
| Azure | Container Apps + Azure Database for PostgreSQL Flexible Server ([deploy/azure/README.md](../deploy/azure/README.md)) |

## The image

`ghcr.io/OWNER/contextcolony:<version>` (also `latest`), for `linux/amd64` and `linux/arm64`. `OWNER` is a
placeholder for the GitHub user or organization that publishes the image; replace it, or build your own with
`docker build -t contextcolony:local .`.

| Entry point | Command |
|---|---|
| API, dashboard, MCP Streamable HTTP (default) | `dotnet ContextColony.Api.dll` (listens on 8080) |
| Background worker | `dotnet /app/worker/ContextColony.Worker.dll` |
| MCP over stdio | `/app/mcp/contextcolony-mcp` (also `contextcolony-mcp` on `PATH`) |

The container runs as a non-root user (uid 1654), stores clones under `/data/repos` (mount a volume at `/data`),
exposes `/health/live` and `/health/ready`, and applies database migrations when the API starts.

Requirements: PostgreSQL 15+ with the `vector` (pgvector) and `pg_trgm` extensions available. The
`pgvector/pgvector:pg17` image used by Compose includes both.

## Local

```bash
docker compose up -d --build
```

Binds to `127.0.0.1:8080`. To make the instance reachable from other machines on a trusted network set
`CONTEXTCOLONY_BIND_ADDRESS=0.0.0.0` and `CONTEXTCOLONY_PUBLIC_URL=http://<host>:8080`, but prefer HTTPS (below) as soon as
others connect.

## Team server with HTTPS (any VPS)

1. Point a DNS record (for example `colony.example.com`) at the server. Open TCP 80 and 443 (and UDP 443 for HTTP/3).
2. Install Docker Engine and the Compose plugin, clone the repository (or copy `docker-compose*.yml`,
   `deploy/caddy/Caddyfile`, `.env.example` and `scripts/`).
3. Configure `.env`:

   ```dotenv
   POSTGRES_PASSWORD=<long random letters and digits>
   CONTEXTCOLONY_DOMAIN=colony.example.com
   CONTEXTCOLONY_PUBLIC_URL=https://colony.example.com
   CONTEXTCOLONY_IMAGE=ghcr.io/OWNER/contextcolony:0.1.0
   ```

4. Start:

   ```bash
   docker compose -f docker-compose.yml -f docker-compose.prod.yml up -d
   ```

The production override:

- adds **Caddy** in front of the app, obtaining and renewing certificates automatically
  ([deploy/caddy/Caddyfile](../deploy/caddy/Caddyfile)); `/mcp` is proxied without buffering so streaming
  responses work, WebSockets for SignalR (`/hubs/events`) are proxied automatically;
- removes the app's host port (only Caddy is published);
- sets `App__PublicUrl=https://${CONTEXTCOLONY_DOMAIN}` and `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`;
- applies CPU/memory limits and bounded JSON log files.

Full walkthrough including firewall, backups via cron and upgrades: [deploy/vps/README.md](../deploy/vps/README.md).

### Using your own reverse proxy

Requirements for any proxy in front of ContextColony:

- forward `Host`, `X-Forwarded-For` and `X-Forwarded-Proto`, and set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`;
- support WebSocket upgrades on `/hubs/`;
- disable response buffering and use long read timeouts on `/mcp` (Streamable HTTP may stream server-sent events);
- terminate TLS; set `CONTEXTCOLONY_PUBLIC_URL` to the external `https://` URL.

See the nginx example: [deploy/nginx/contextcolony.conf](../deploy/nginx/contextcolony.conf).

## Azure Container Apps

[deploy/azure/](../deploy/azure/) contains a Bicep template that provisions a Log Analytics workspace, a Container
Apps environment, Azure Database for PostgreSQL Flexible Server (with `vector` and `pg_trgm` allow-listed), the API
container app with external ingress on port 8080 and secrets, and optionally a dedicated worker container app.
Follow [deploy/azure/README.md](../deploy/azure/README.md).

## Scaling background work

Indexing, embedding backfills, consolidation and reevaluation run as jobs in a PostgreSQL-backed queue. Workers
claim jobs with `FOR UPDATE SKIP LOCKED`, and idempotency keys prevent duplicate jobs, so any number of job runners
can run concurrently.

- **Default:** the API process runs the job runner (`Workers__Enabled=true`). Fine for small and medium installs.
- **Dedicated workers:** start the `scale` profile and add replicas:

  ```bash
  docker compose --profile scale up -d --scale worker=2
  ```

  Optionally set `WORKERS_ENABLED=false` in `.env` so the API process only serves requests (recommended when
  indexing large repositories, so dashboard and MCP latency stay low).
- On Azure, deploy the optional worker container app and set `Workers__Enabled=false` on the API app.

Workers need the same configuration as the API (connection string, AI settings, `/data` volume, `/repos` mount
for local repositories). Real-time events from workers reach dashboards through PostgreSQL `NOTIFY`.

The API itself is stateless apart from the database (Data Protection keys and settings are stored in PostgreSQL),
so multiple API replicas can run behind a load balancer; SignalR clients need sticky sessions or WebSockets-only
transport in that case.

## Multiple engineers on one server

1. Each engineer gets a user account (workspace **Members**) with an appropriate role.
2. Each engineer (or each machine) creates their own agent key with the minimum scopes.
3. Everyone points their agent at `https://colony.example.com/mcp`, ideally with a committed `.mcp.json` that reads
   the key from the environment (see [integrations/README.md](../integrations/README.md)).
4. Contributions from one engineer's agent become available to everyone else in the workspace once accepted by the
   review policy.

## Security checklist

See the hardening checklist in [SECURITY.md](../SECURITY.md) and [security.md](security.md).
