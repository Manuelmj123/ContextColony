# Deploying ContextColony on a Docker VPS

A single Linux server running Docker is enough for a team deployment: PostgreSQL, the
ContextColony API (with embedded background workers) and Caddy for automatic HTTPS, all with
Docker Compose. No Kubernetes and no cloud-specific services are required.

## 1. Size the server

| Team / ecosystem | vCPU | RAM | Disk |
|---|---|---|---|
| Up to ~20 repositories, a few engineers | 2 | 4 GB | 40 GB SSD |
| ~100 repositories, tens of engineers | 4 | 8 GB | 100 GB SSD |
| Add the `ollama` profile (local LLM) | +4 | +8 GB | +20 GB (or a GPU host) |

Any distribution with Docker Engine 24+ and the Compose v2 plugin works (Ubuntu 24.04 LTS and
Debian 12 are tested choices).

## 2. Install Docker

```bash
curl -fsSL https://get.docker.com | sh
sudo usermod -aG docker "$USER"   # log out and back in
docker compose version
```

## 3. DNS and firewall

1. Create a DNS `A` (and `AAAA` if you have IPv6) record, e.g. `colony.example.com`, pointing at
   the server's public IP.
2. Allow inbound SSH, HTTP and HTTPS only. With `ufw`:

   ```bash
   sudo ufw default deny incoming
   sudo ufw allow OpenSSH
   sudo ufw allow 80/tcp
   sudo ufw allow 443/tcp
   sudo ufw allow 443/udp     # HTTP/3 (optional)
   sudo ufw enable
   ```

   Note: ports published by Docker bypass `ufw` rules. The production override publishes only
   80/443 (Caddy); PostgreSQL and the app port are not published.

## 4. Install ContextColony

```bash
sudo mkdir -p /opt/contextcolony && sudo chown "$USER" /opt/contextcolony
git clone https://github.com/OWNER/contextcolony.git /opt/contextcolony   # OWNER = publishing org/user
cd /opt/contextcolony
cp .env.example .env
```

Edit `.env`:

```dotenv
POSTGRES_PASSWORD=<long random letters+digits>     # e.g. openssl rand -base64 36 | tr -dc A-Za-z0-9
CONTEXTCOLONY_DOMAIN=colony.example.com
CONTEXTCOLONY_PUBLIC_URL=https://colony.example.com
# Use the published image instead of building on the server (recommended):
CONTEXTCOLONY_IMAGE=ghcr.io/OWNER/contextcolony:0.1.0
# Optional unattended admin creation:
CONTEXTCOLONY_ADMIN_EMAIL=admin@example.com
CONTEXTCOLONY_ADMIN_PASSWORD=<strong password>
```

`chmod 600 .env` — it contains secrets.

Start the stack with the production override:

```bash
docker compose -f docker-compose.yml -f docker-compose.prod.yml pull
docker compose -f docker-compose.yml -f docker-compose.prod.yml up -d
scripts/smoke-test.sh https://colony.example.com
```

The production override (`docker-compose.prod.yml`):

- adds Caddy ([../caddy/Caddyfile](../caddy/Caddyfile)), which obtains and renews Let's Encrypt
  certificates automatically for `CONTEXTCOLONY_DOMAIN` and proxies `/mcp` without buffering
  (streaming) and `/hubs` WebSockets;
- removes the app's host port (only Caddy is reachable);
- sets `App__PublicUrl=https://$CONTEXTCOLONY_DOMAIN` and enables forwarded headers;
- applies CPU/memory limits and bounded JSON log files.

Tip: create a shell alias so you don't have to repeat the file list:

```bash
alias dcp='docker compose -f docker-compose.yml -f docker-compose.prod.yml'
```

Prefer nginx? See [../nginx/contextcolony.conf](../nginx/contextcolony.conf) and keep the base
compose file (the app is published on `127.0.0.1:8080` only).

## 5. Indexing repositories on the server

Remote repositories (GitHub, Azure DevOps, generic Git) are cloned inside the `colony-data` volume;
register them in the dashboard with a read-only access token. To index directories that already
exist on the server, set `REPOS_DIR=/srv/repos` in `.env`; it is mounted read-only at `/repos`.

## 6. Connect engineers

Each engineer (or CI agent) gets their own agent key from the dashboard (Agents page), with the
scopes they need (Read, Contribute, Review) and an optional repository allow-list. Then:

```bash
claude mcp add --transport http contextcolony https://colony.example.com/mcp \
  --header "Authorization: Bearer <YOUR_API_KEY>"
```

Codex CLI and other MCP clients: [../../integrations/README.md](../../integrations/README.md).

## 7. Scale background workers

Heavy indexing can be moved off the API process:

```bash
# .env: WORKERS_ENABLED=false   (optional: keep jobs out of the API process)
docker compose -f docker-compose.yml -f docker-compose.prod.yml --profile scale up -d --scale worker=2
```

Workers claim jobs with `FOR UPDATE SKIP LOCKED`, so any number can run concurrently.

## 8. Backups

Everything ContextColony knows lives in PostgreSQL (the clone cache is re-creatable).

```bash
COMPOSE_FILES="docker-compose.yml docker-compose.prod.yml" scripts/backup.sh
```

Daily cron job keeping 14 days (`crontab -e`):

```cron
0 3 * * * cd /opt/contextcolony && COMPOSE_FILES="docker-compose.yml docker-compose.prod.yml" scripts/backup.sh >> backups/backup.log 2>&1 && find backups -name '*.dump' -mtime +14 -delete
```

Copy backups off the server (e.g. `rclone`, `restic`, object storage). They contain the Data
Protection keys that encrypt stored credentials: treat them as secrets.

Restore:

```bash
COMPOSE_FILES="docker-compose.yml docker-compose.prod.yml" scripts/restore.sh backups/<file>.dump
```

## 9. Upgrades

```bash
cd /opt/contextcolony
git pull --ff-only                       # updates compose files and scripts
# bump CONTEXTCOLONY_IMAGE in .env to the new version, then:
scripts/upgrade.sh --prod                # backup, pull, restart, smoke test
```

Database migrations are applied automatically when the API starts. Read the
[CHANGELOG](../../CHANGELOG.md) before upgrading across minor versions.

## 10. Operations checklist

- [ ] `.env` has a strong `POSTGRES_PASSWORD` and `chmod 600`
- [ ] Only ports 22/80/443 reachable from the internet
- [ ] Image pinned to a version tag
- [ ] Nightly backups copied off-host, restore tested
- [ ] Agent keys issued per person/agent with least-privilege scopes; revoke on departure
- [ ] Unattended OS security updates enabled
- [ ] Logs: `docker compose logs -f contextcolony` (JSON files rotated at 5 x 20 MB); optional
      OpenTelemetry export via `OTEL_EXPORTER_OTLP_ENDPOINT`

More: [../../docs/operations.md](../../docs/operations.md), [../../docs/troubleshooting.md](../../docs/troubleshooting.md).
