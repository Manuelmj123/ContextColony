# Troubleshooting

Start with:

```bash
docker compose ps
docker compose logs --tail 200 contextcolony
./scripts/smoke-test.sh
```

## Installation and startup

### Docker is not running / `Cannot connect to the Docker daemon`

Start Docker Desktop (Windows, macOS) or `sudo systemctl start docker` (Linux). On Linux, add your user to the
`docker` group or use `sudo`. `docker compose version` must report Compose v2.

### `port is already allocated` / `address already in use`

Another process uses port 8080. Set another port in `.env` and restart:

```dotenv
CONTEXTCOLONY_PORT=8090
CONTEXTCOLONY_PUBLIC_URL=http://localhost:8090
```

### The first build is slow

The first `docker compose up --build` restores NuGet and npm packages and compiles the backend and dashboard.
Subsequent builds use the layer cache. To avoid building, use a published image:
`CONTEXTCOLONY_IMAGE=ghcr.io/manuelmj123/contextcolony:<version>` and `docker compose pull`.

### `/health/ready` never becomes healthy

Check `docker compose logs contextcolony`. Common causes:

- **Database authentication failed** (`password authentication failed for user`): `POSTGRES_PASSWORD` was changed
  in `.env` after the `postgres-data` volume was created. PostgreSQL keeps the original password. Either restore the
  old value, change it inside PostgreSQL (see [operations.md](operations.md#rotating-the-postgresql-password)), or,
  on a throwaway installation, `docker compose down -v` to start fresh.
- **Password with special characters:** use only letters and digits; `;` or quotes break the connection string.
- **Postgres still starting:** the API retries for about a minute; check `docker compose logs postgres`.

### Shell scripts fail on Windows with `/usr/bin/env: 'bash\r'` or `$'\r': command not found`

The `.sh` files were checked out with CRLF line endings. The repository's `.gitattributes` forces LF; commit or stash any local changes first (the reset below discards them), then re-checkout:

```bash
git config core.autocrlf false
git rm --cached -r . && git reset --hard
```

Or use the PowerShell scripts (`scripts\bootstrap.ps1`, `backup.ps1`, `restore.ps1`).

### PowerShell refuses to run scripts

Run them with `powershell -ExecutionPolicy Bypass -File scripts\bootstrap.ps1`.

## Repositories and indexing

### Local repository: path not found under `/repos`

- The source must be the path **inside the container**, e.g. `/repos/orders-api`, not the host path.
- `REPOS_DIR` in `.env` must point at the parent folder, and you must run `docker compose up -d` after changing it.
  Verify with `docker compose exec contextcolony ls /repos`.
- Windows: use forward slashes (`REPOS_DIR=C:/Users/you/source/repos`). With Docker Desktop's WSL 2 backend, folders
  on Windows drives are shared automatically; if the mount is empty, check **Settings**, **Resources**, **File
  sharing** (Hyper-V backend) or that the drive is accessible. Folders inside a WSL distribution can be referenced
  as `\\wsl$\<distro>\home\you\src` or, better, run `docker compose` from inside that distribution.
- macOS: the folder must be under a path shared with Docker Desktop (**Settings**, **Resources**, **File sharing**).

### Changes in a Local repository are not picked up

Plain folders are compared by content hash on each sync. Trigger **Sync** on the repository page, or wait for the
automatic sync interval. Files matching the exclusion globs or larger than the maximum file size are skipped.

### Remote clone fails (authentication)

Use an access token with read access to the repository and the right provider. For GitHub fine-grained tokens,
grant "Contents: read". For Azure DevOps, a PAT with "Code (Read)". The error is shown on the repository page and in
the job list.

### Webhooks do nothing

`CONTEXTCOLONY_PUBLIC_URL` must be reachable from the Git host (not `localhost`). The secret configured on the Git
host must match the one generated on the repository page. Check the job list for webhook-triggered jobs.

### Indexing seems stuck

Open **Jobs**: a job shows progress, attempts and errors. Jobs are idempotent and are retried; you can cancel and
re-run **Reindex**. If you disabled `WORKERS_ENABLED` make sure a worker runs (`docker compose --profile scale up -d`).

## AI providers

### Ollama: `model not found`

The `ollama-pull` helper pulls the models once when the `ollama` profile starts. Check
`docker compose --profile ollama logs ollama-pull`; pull manually with
`docker compose exec ollama ollama pull nomic-embed-text`. The model names in `AI_*_MODEL` must match the pulled
names exactly (e.g. `qwen2.5:3b`). From inside the container, the endpoint is `http://ollama:11434` (not
`localhost`).

### Search quality dropped or no vector results after changing the embedding model

Vectors are only compared with vectors of the same model and dimension. After switching the embedding provider or
model (for example from `builtin-hash-v1` with 384 dimensions to `nomic-embed-text` with 768), existing content must
be re-embedded: the platform schedules an embedding backfill job, or trigger **Reindex** on the repositories. Until
it finishes, full-text and identifier search still work. Make sure `AI_EMBEDDING_DIMENSIONS` matches the model.

### AI features stopped working

The monthly budget (`AI_MONTHLY_BUDGET_USD` / Settings) may be exhausted: paid calls stop and the platform falls back
to deterministic behavior. Check **Settings**, **AI providers**, usage. Use the **Test** button to verify
connectivity and keys. Remember that dashboard-saved AI settings override the `.env` defaults.

## Agents and MCP

| Symptom | Cause and fix |
|---|---|
| `401 Unauthorized` from `/mcp` | Missing, mistyped or revoked agent key. Check the `Authorization: Bearer <key>` header and that the environment variable is set in the shell that starts the agent |
| `403 Forbidden` on a tool | The agent lacks the scope (contribution tools need **Contribute**) or the repository is outside its allow-list |
| `429 Too Many Requests` | Per-key rate limit (`MCP_RATE_LIMIT_PER_MINUTE`, default 120/min) |
| Claude Code shows the server as failed | Run `claude mcp list`; for HTTP verify the URL ends in `/mcp`; on Windows use `$env:CONTEXTCOLONY_API_KEY` in PowerShell |
| stdio: `Error: No such container: contextcolony` | The stack is not running or was started with a different project/container name. `docker compose up -d`, then `docker ps` should list `contextcolony` |
| stdio: hangs or exits immediately | Use `docker exec -i` (interactive stdin, no `-t`), and pass the key with `-e CONTEXTCOLONY_API_KEY=...` |
| Agent gets empty context | Repositories are still indexing, or the agent's allow-list excludes them. Try the same query in the dashboard **Playground** |

More in [integrations/README.md](../integrations/README.md).

## HTTPS / production

### Caddy cannot obtain a certificate

- The DNS record for `CONTEXTCOLONY_DOMAIN` must point at the server's public IP (check with `nslookup`).
- Ports 80 and 443 must be reachable from the internet (cloud firewall / security group and host firewall).
- No other service may bind 80/443 on the host.
- Let's Encrypt rate limits apply after repeated failures; check `docker compose -f docker-compose.yml -f docker-compose.prod.yml logs caddy`.

### `CONTEXTCOLONY_DOMAIN` required error

The production override refuses to start without `CONTEXTCOLONY_DOMAIN` in `.env`.

### Links in the dashboard or setup snippets point to `localhost`

Set `CONTEXTCOLONY_PUBLIC_URL` to the public `https://` URL and recreate the containers (`docker compose up -d`).

### Real-time updates do not appear behind a proxy

Your proxy must allow WebSocket upgrades on `/hubs/`. See [deploy/nginx/contextcolony.conf](../deploy/nginx/contextcolony.conf).

## Getting help

Search existing GitHub issues, then open a new one with the bug report template, including versions, deployment type
and relevant logs (remove secrets and source code you cannot share). Security issues: see [SECURITY.md](../SECURITY.md).

## `docker exec ... /app/mcp/contextcolony-mcp` fails on Windows with `C:/Program Files/Git/app/...`

Git Bash (MSYS) rewrites arguments that look like absolute Unix paths. Use the binary name on `PATH` instead —
`docker exec -i -e CONTEXTCOLONY_API_KEY=... contextcolony contextcolony-mcp` — or set `MSYS_NO_PATHCONV=1`.
All generated setup snippets already use the `PATH` form.
