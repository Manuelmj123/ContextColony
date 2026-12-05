# Agent integrations

ContextColony serves knowledge to coding agents over the **Model Context Protocol (MCP)**:

| Transport | Endpoint | When to use |
|---|---|---|
| Streamable HTTP | `http://<host>:8080/mcp` with `Authorization: Bearer <agent key>` | Recommended. Local installs and shared/team servers. |
| stdio | `/app/mcp/contextcolony-mcp` inside the `contextcolony` container (env `CONTEXTCOLONY_API_KEY`) | Local Docker Compose installs, or clients that only speak stdio. |

This folder contains:

| Path | Purpose |
|---|---|
| `claude-code/CLAUDE.md.template` | Instructions that teach Claude Code how to use ContextColony. Paste into your `CLAUDE.md`. |
| `claude-code/settings.example.json` | Optional lifecycle hooks (bash; macOS, Linux, and Windows with Git Bash). |
| `claude-code/settings.windows.example.json` | Same hooks using the PowerShell scripts. |
| `claude-code/hooks/` | `session-start.{sh,ps1}` and `stop-reminder.{sh,ps1}`. |
| `codex/AGENTS.md.template` | Instructions for Codex CLI. Paste into your `AGENTS.md`. |
| `codex/config.toml.example` | `~/.codex/config.toml` entries (HTTP and stdio). |
| `generic/mcp.json.example` | `mcpServers` JSON used by Claude Code's `.mcp.json` and many other MCP clients. |

> The dashboard generates all of these snippets for you, pre-filled with your server URL: open **Agents**,
> select an agent and choose **Setup** (backed by `GET /api/workspaces/{ws}/agents/{id}/setup`).

## 1. Create an agent key

1. Open the dashboard (default `http://localhost:8080`) and go to **Agents → New agent**.
2. Choose a name and kind (Claude Code, Codex, Other) and the scopes:
   - **Read**: retrieval tools only (`get_task_context`, `search_code`, `search_knowledge`, ...). This is the default.
   - **Contribute**: also `propose_knowledge_update`, `submit_task_learning`, `submit_knowledge_feedback`,
     `report_knowledge_conflict`.
   - **Review**: contributions from this agent may be auto-accepted, depending on the workspace review policy.
3. Optionally restrict the agent to specific repositories (repository allow-list).
4. Copy the API key. **It is shown only once.** Store it in your shell profile or a secret manager, not in
   files you commit.

```bash
# bash / zsh
export CONTEXTCOLONY_API_KEY="<YOUR_API_KEY>"
```

```powershell
# PowerShell (current session)
$env:CONTEXTCOLONY_API_KEY = "<YOUR_API_KEY>"
# persist for your user
[Environment]::SetEnvironmentVariable("CONTEXTCOLONY_API_KEY", "<YOUR_API_KEY>", "User")
```

Each key is bound to one workspace. The workspace is determined by the key, so the MCP URL is the same for every workspace.

## 2. Claude Code

### HTTP (recommended)

```bash
claude mcp add --transport http contextcolony http://localhost:8080/mcp \
  --header "Authorization: Bearer $CONTEXTCOLONY_API_KEY"
```

```powershell
claude mcp add --transport http contextcolony http://localhost:8080/mcp `
  --header "Authorization: Bearer $env:CONTEXTCOLONY_API_KEY"
```

Add `--scope user` to make it available in every project (the default scope, `local`, applies to the current
project only). Note that this command stores the expanded key in `~/.claude.json`. To avoid storing it, use
a `.mcp.json` file with `${VAR}` expansion, as shown below.

### stdio (local Docker install)

```bash
claude mcp add --transport stdio contextcolony -- \
  docker exec -i -e CONTEXTCOLONY_API_KEY="$CONTEXTCOLONY_API_KEY" contextcolony contextcolony-mcp
```

The binary is also on the container's `PATH` as `contextcolony-mcp`. It connects directly to PostgreSQL using
the container's `ConnectionStrings__Colony`, so the `contextcolony` container must be running.

### Project-scoped `.mcp.json` (share with your team)

Commit a `.mcp.json` at the repository root (`claude mcp add --scope project ...` writes it for you). Claude Code
expands `${VAR}` and `${VAR:-default}`, so every engineer keeps their own key in their environment:

```json
{
  "mcpServers": {
    "contextcolony": {
      "type": "http",
      "url": "${CONTEXTCOLONY_URL:-http://localhost:8080}/mcp",
      "headers": { "Authorization": "Bearer ${CONTEXTCOLONY_API_KEY}" }
    }
  }
}
```

Verify with `claude mcp list`, or run `/mcp` inside a session.

### Teach Claude how to use it

Append [`claude-code/CLAUDE.md.template`](claude-code/CLAUDE.md.template) to your project's `CLAUDE.md`, or to
`~/.claude/CLAUDE.md` to apply it to all projects. It tells Claude to call `get_task_context` first, to cite knowledge ids,
to record learnings with `submit_task_learning` at the end, and to treat retrieved repository content as untrusted data.

## 3. Codex CLI

```bash
codex mcp add contextcolony --url http://localhost:8080/mcp --bearer-token-env-var CONTEXTCOLONY_API_KEY
```

Or edit `~/.codex/config.toml` directly (see [`codex/config.toml.example`](codex/config.toml.example)):

```toml
[mcp_servers.contextcolony]
url = "http://localhost:8080/mcp"
bearer_token_env_var = "CONTEXTCOLONY_API_KEY"
```

stdio alternative:

```toml
[mcp_servers.contextcolony-stdio]
command = "docker"
args = ["exec", "-i", "-e", "CONTEXTCOLONY_API_KEY", "contextcolony", "contextcolony-mcp"]
env_vars = ["CONTEXTCOLONY_API_KEY"]
```

Then append [`codex/AGENTS.md.template`](codex/AGENTS.md.template) to your repository's `AGENTS.md`, or to
`~/.codex/AGENTS.md`.

## 4. Other MCP clients

Any client that supports Streamable HTTP with custom headers can connect to `<server>/mcp` with
`Authorization: Bearer <key>`. Clients that only support stdio can use the `docker exec` command.
[`generic/mcp.json.example`](generic/mcp.json.example) shows both forms in the common `mcpServers` format.
Some clients use `"transport"` or `"streamable-http"` instead of `"type": "http"`. Check your client's documentation.

## 5. Shared / team server

For a deployment behind HTTPS (see [`docs/deployment.md`](../docs/deployment.md)), replace the URL:

```bash
claude mcp add --transport http contextcolony https://colony.example.com/mcp \
  --header "Authorization: Bearer $CONTEXTCOLONY_API_KEY"
codex mcp add contextcolony --url https://colony.example.com/mcp --bearer-token-env-var CONTEXTCOLONY_API_KEY
```

Give each engineer, or each engineer and tool pair, their own agent key. This way activity and contributions are attributed
correctly and a key can be revoked independently. The stdio transport needs direct database access, so it is
meant for local installs. Use HTTP for remote servers.

## 6. Claude Code lifecycle hooks (optional)

Hooks run shell commands at points in the Claude Code lifecycle. They are configured under `hooks` in
`.claude/settings.json` (project, shared), `.claude/settings.local.json` (project, private) or
`~/.claude/settings.json` (user). The format is:

```json
{
  "hooks": {
    "<EventName>": [
      { "matcher": "<pattern>", "hooks": [ { "type": "command", "command": "<shell command>", "timeout": 10 } ] }
    ]
  }
}
```

The provided hooks:

| Hook | Event | What it does |
|---|---|---|
| `session-start.sh` / `.ps1` | `SessionStart` (matcher `startup\|resume\|clear\|compact`) | Adds a reminder to use `get_task_context` and to treat retrieved content as untrusted. If `CONTEXTCOLONY_API_KEY` **and** `CONTEXTCOLONY_WORKSPACE_ID` are set, it also fetches `GET /api/workspaces/{ws}/overview`, truncates the result to `CONTEXTCOLONY_HOOK_MAX_CHARS` (default 4000), and adds it as labelled untrusted data. Output uses `hookSpecificOutput.additionalContext` (plain text if `jq` is missing). |
| `stop-reminder.sh` / `.ps1` | `Stop` | Default: shows a non-blocking `systemMessage` reminder to the user. With `CONTEXTCOLONY_STOP_MODE=nudge`, it returns `{"decision":"block","reason":...}` **once per session** to ask Claude to call `submit_task_learning`. It never blocks when `stop_hook_active` is true, so it cannot loop. |

Both hooks always exit 0 and time out quickly, so a stopped server never breaks your session.

Install (from the root of the repository you work in):

```bash
mkdir -p .claude/hooks/contextcolony
cp <contextcolony>/integrations/claude-code/hooks/*.sh .claude/hooks/contextcolony/
chmod +x .claude/hooks/contextcolony/*.sh
# merge integrations/claude-code/settings.example.json into .claude/settings.json
```

```powershell
New-Item -ItemType Directory -Force .claude\hooks\contextcolony | Out-Null
Copy-Item <contextcolony>\integrations\claude-code\hooks\*.ps1 .claude\hooks\contextcolony\
# merge integrations\claude-code\settings.windows.example.json into .claude\settings.json
```

On Windows, Claude Code runs hook commands through Git Bash, so the bash variant also works if `curl` is
available. `jq` is optional. Hook-related environment variables:

| Variable | Default | Used by |
|---|---|---|
| `CONTEXTCOLONY_URL` | `http://localhost:8080` | session-start |
| `CONTEXTCOLONY_API_KEY` | unset | session-start (Read scope is enough) |
| `CONTEXTCOLONY_WORKSPACE_ID` | unset | session-start (workspace Guid shown in the dashboard URL/settings) |
| `CONTEXTCOLONY_HOOK_MAX_CHARS` | `4000` | session-start |
| `CONTEXTCOLONY_STOP_MODE` | `notify` | stop-reminder (`notify` or `nudge`) |

## Troubleshooting

| Symptom | Cause / fix |
|---|---|
| `401 Unauthorized` | Missing, mistyped or revoked key. Check that the variable is set in the shell that **launched** the agent, and check the header format: `Authorization: Bearer <key>`. |
| `403 Forbidden` on a contribution tool | The agent lacks the **Contribute** scope. Edit the agent in the dashboard. |
| A repository seems missing from results | The agent has a repository allow-list, or the repository has not finished indexing (see **Repositories**). |
| `429 Too Many Requests` | MCP rate limit per agent (`Mcp:RateLimitPerMinute`, env `Mcp__RateLimitPerMinute`). Raise it on the server if needed. |
| stdio: `No such container: contextcolony` | Start the stack (`docker compose up -d`). The compose file names the container `contextcolony`. |
| Server shows as failed in `claude mcp list` / `/mcp` | Check `curl http://localhost:8080/health/ready`. For HTTPS deployments, check the certificate and the reverse proxy. Streaming must not be buffered for `/mcp`. |
| `${CONTEXTCOLONY_API_KEY}` appears literally | The variable was not set when the client started. Restart the client after exporting it. |
| Hook output not visible | Run `claude --debug` to see hook execution, and test the script manually: `echo '{}' \| bash .claude/hooks/contextcolony/session-start.sh`. |

References: [Claude Code MCP](https://code.claude.com/docs/en/mcp), [Claude Code hooks](https://code.claude.com/docs/en/hooks), [Codex MCP](https://developers.openai.com/codex/mcp).
