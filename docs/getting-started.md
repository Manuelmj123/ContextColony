# Getting started

This guide takes you from a fresh clone to a coding agent that uses ContextColony, in about ten minutes.
Everything runs locally in Docker; no cloud account or paid API is required.

## 1. Requirements

| OS | Requirement |
|---|---|
| Windows 10/11 | Docker Desktop (WSL 2 backend). PowerShell 5.1+ or Git Bash for the scripts |
| macOS | Docker Desktop (Apple silicon and Intel images are published) |
| Linux | Docker Engine 24+ with the Compose v2 plugin (`docker compose version`) |

Allow 4 GB of RAM for Docker (8 GB if you enable the Ollama profile) and a few GB of disk.

## 2. Configure and start

```bash
git clone https://github.com/OWNER/contextcolony.git
cd contextcolony
```

(`OWNER` is a placeholder for the GitHub user or organization hosting the project.)

### Option A: bootstrap script (recommended)

```bash
./scripts/bootstrap.sh
```

```powershell
powershell -ExecutionPolicy Bypass -File scripts\bootstrap.ps1
```

The script checks Docker, creates `.env` from `.env.example` with a random `POSTGRES_PASSWORD`, builds and starts
the stack, waits for `/health/ready` and prints the next steps. Pass `--profile ollama` (`-Profiles ollama` in
PowerShell) to also start local AI models.

### Option B: manually

```bash
cp .env.example .env        # edit POSTGRES_PASSWORD and anything else you need
docker compose up -d --build
```

The first build compiles the backend and the dashboard and takes a few minutes. Database migrations run
automatically when the API starts. Check status with:

```bash
docker compose ps
docker compose logs -f contextcolony
./scripts/smoke-test.sh
```

Open **http://localhost:8080**. By default the port is bound to `127.0.0.1` only (see `CONTEXTCOLONY_BIND_ADDRESS`).

## 3. First-run onboarding

The dashboard opens an onboarding wizard on first start (`GET /api/setup/status` reports `needsSetup: true`):

1. **Admin account and workspace.** Create the first administrator and a workspace (an ecosystem of related
   repositories). For unattended installs you can instead set `CONTEXTCOLONY_ADMIN_EMAIL` and
   `CONTEXTCOLONY_ADMIN_PASSWORD` in `.env` before the first start.
2. **AI provider (optional).** The builtin local embedding model is preselected and needs no configuration. You can
   connect Ollama or a cloud provider now or later in **Settings**; see [ai-providers.md](ai-providers.md).
3. **Register repositories.** See the next section.
4. **Connect an agent.** Create an agent key and copy the setup command.

## 4. Register repositories

### The bundled demo ecosystem

`docker-compose.yml` mounts `REPOS_DIR` (default `./examples`) read-only at `/repos` in the container. Add these as
**Local** repositories:

| Name | Source |
|---|---|
| storefront-web | `/repos/storefront-web` |
| orders-api | `/repos/orders-api` |
| catalog-service | `/repos/catalog-service` |
| billing-worker | `/repos/billing-worker` |

Indexing starts immediately; progress appears live on the Repositories and Overview pages. When it finishes, open
the **Architecture graph** to see the cross-repository relationships (storefront to orders-api and catalog-service,
catalog-service to orders-api, orders-api to billing-worker through the `order-created` event, orders-api to Stripe).
See [examples/README.md](../examples/README.md) for what the platform should discover.

### Your own local code

Set `REPOS_DIR` in `.env` to a folder containing your repositories, then `docker compose up -d`:

```dotenv
REPOS_DIR=C:/Users/you/source/repos     # Windows (forward slashes)
REPOS_DIR=/Users/you/src                # macOS
REPOS_DIR=/home/you/src                 # Linux
```

Register each repository as Local with source `/repos/<folder>`. Local folders do not need to be Git repositories;
changes are detected from file content hashes. In Git repositories, commits are also mined for knowledge.

### Remote repositories

Add GitHub, Azure DevOps or any Git URL with a branch and, for private repositories, an access token (stored
encrypted). Use read-only tokens. Remote repositories are cloned into the `colony-data` volume and synced on a
schedule (`SyncIntervalMinutes`, default 30) or through webhooks: each repository page shows its webhook URL and can
generate a secret.

## 5. Connect Claude Code or Codex

1. **Agents**, **New agent**: choose a name, kind and scopes. Start with **Read**; add **Contribute** so the agent can
   submit what it learned. Copy the key (shown once).
2. Register the MCP server:

   ```bash
   export CONTEXTCOLONY_API_KEY="<YOUR_API_KEY>"
   claude mcp add --transport http contextcolony http://localhost:8080/mcp \
     --header "Authorization: Bearer $CONTEXTCOLONY_API_KEY"
   ```

   For Codex, add to `~/.codex/config.toml`:

   ```toml
   [mcp_servers.contextcolony]
   url = "http://localhost:8080/mcp"
   bearer_token_env_var = "CONTEXTCOLONY_API_KEY"
   ```

3. Add [`integrations/claude-code/CLAUDE.md.template`](../integrations/claude-code/CLAUDE.md.template) (or the Codex
   [`AGENTS.md.template`](../integrations/codex/AGENTS.md.template)) to your project instructions.
4. Try it: ask the agent *"Add a discountCode field to order creation. What else must change?"* It should call
   `get_task_context` and `analyze_change_impact` and point to storefront-web, orders-api and billing-worker.

stdio, `.mcp.json`, PowerShell, hooks and team servers: [integrations/README.md](../integrations/README.md).

## 6. Watch it learn

- At the end of a task the agent calls `submit_task_learning`. Depending on the workspace review policy the
  contribution becomes Active or appears in **Learning center**, **Review queue**.
- Mark knowledge helpful or not in the Knowledge explorer (agents do the same with `submit_knowledge_feedback`).
- Edit a file in an indexed repository and sync: knowledge whose evidence changed is flagged for review.
- Use the **Playground** to run `task-context` and search queries and inspect citations without an agent.

## Next steps

- [Configuration reference](configuration.md)
- [Fully local AI with Ollama](ai-providers.md)
- [Deploy for your team](deployment.md)
- [Backups and upgrades](operations.md)
- [Troubleshooting](troubleshooting.md)
