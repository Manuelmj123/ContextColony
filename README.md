# ContextColony

**Collective engineering intelligence for AI coding agents.** ContextColony indexes all of your repositories, builds a
cross-repository knowledge graph and a persistent engineering memory, and serves it to Claude Code, Codex CLI and any
other MCP client, so every agent session starts with an understanding of the whole system, and the system gets
smarter as engineers and agents work.

[License: MIT](LICENSE) · [Documentation](docs/) · [Getting started](docs/getting-started.md) ·
[Integrations](integrations/README.md) · [Changelog](CHANGELOG.md)

---

## Why

Coding agents are good inside a single repository and blind outside it. In a real ecosystem, a change to an
endpoint in one service breaks a consumer in another; a convention lives in a wiki nobody reads; the solution to a
recurring bug was found last month by a different engineer's agent and then forgotten. Each new session starts
from zero, re-reads the codebase, and burns tokens rediscovering the same facts.

ContextColony gives agents a shared, persistent, continuously learning context layer:

- **Cross-repository understanding.** Which services call `POST /api/orders`? Who consumes the `order-created`
  event? Which repositories write to the `invoices` table? Answered from a graph built by static analysis, across
  languages.
- **Engineering memory.** Architecture decisions, conventions, business rules, known issues and solved problems are
  stored with provenance (repository, file, line, commit) and a trust level, and retrieved when relevant.
- **Continuous learning without fine-tuning.** Agents and engineers contribute what they learn; contributions are
  validated against the index, reviewed per policy, deduplicated, consolidated and re-verified when code changes.
  Feedback on retrieved knowledge improves ranking.
- **Token-efficient context.** `get_task_context` assembles a compact, token-budgeted briefing for a task instead
  of having the agent read dozens of files.
- **Runs anywhere, fully local if you want.** One Docker Compose command. The default embedding model is built in
  and runs offline; LLMs are optional and pluggable (Ollama, OpenAI, Azure OpenAI, Anthropic, Gemini,
  OpenAI-compatible).

## Features

| Area | What you get |
|---|---|
| Repositories | Local folders, GitHub, Azure DevOps and generic Git; branches, include/exclude globs, scheduled sync, webhooks, incremental indexing, secret detection and redaction |
| Code intelligence | Roslyn analysis for C#; analyzers for TypeScript/JavaScript, Python, Go, SQL, config and docs; symbols, endpoints, HTTP consumers, tables, events, external integrations, packages |
| Knowledge graph | Repositories, services, endpoints, databases, tables, topics, packages, external services and their relationships, in PostgreSQL; cross-repo resolution through normalized keys |
| Retrieval | Hybrid ranking: pgvector similarity + full-text + exact identifiers + graph proximity + feedback boosts |
| Learning | Discover, Extract, Validate, Store, Retrieve, Feedback, Consolidate, Reevaluate; review policies, conflicts, gaps, revision history |
| Agents (MCP) | Streamable HTTP at `/mcp` and stdio; 18 tools; per-agent keys with Read / Contribute / Review scopes and repository allow-lists; rate limiting |
| Dashboard | Overview, repositories, interactive architecture graph, knowledge explorer, learning center, agents, playground, settings; real-time via SignalR; dark and light themes |
| AI providers | Per-operation providers for embeddings, summarization, extraction and reranking; caching, batching, concurrency limits, token and cost tracking, monthly budget |
| Operations | Single Docker image, automatic migrations, health checks, OpenTelemetry, backup/restore/upgrade scripts, Caddy HTTPS, Azure Container Apps template |

## Architecture

```mermaid
flowchart LR
    subgraph Agents
        CC[Claude Code]
        CX[Codex CLI]
        MC[Other MCP clients]
    end
    subgraph ContextColony
        API["API host<br/>REST + SignalR + MCP /mcp<br/>serves dashboard"]
        STDIO["contextcolony-mcp<br/>(MCP over stdio)"]
        WK["Worker<br/>indexing, consolidation,<br/>reevaluation jobs"]
        DASH[React dashboard]
    end
    PG[("PostgreSQL + pgvector<br/>code index, graph, knowledge,<br/>jobs, settings, audit")]
    GIT[(Git hosts / local folders)]
    AI["AI providers (optional)<br/>builtin, Ollama, OpenAI, ..."]

    CC -- "Streamable HTTP" --> API
    CX -- "Streamable HTTP" --> API
    MC -- "stdio (docker exec)" --> STDIO
    DASH -- "REST + SignalR" --> API
    API --> PG
    STDIO --> PG
    WK --> PG
    WK -- "git CLI (read-only)" --> GIT
    WK -. "embeddings / summaries" .-> AI
    API -. "query embeddings" .-> AI
```

The backend is .NET 10 / ASP.NET Core with Clean Architecture (Domain, Application, Infrastructure, Api, Worker,
Mcp, McpStdio). PostgreSQL is the only infrastructure dependency: it stores the code index, vectors (pgvector),
full-text indexes, the knowledge graph, the job queue and all settings. The background job runner runs inside the
API by default and can be scaled out into separate worker containers.
Details: [docs/architecture.md](docs/architecture.md).

## Quickstart

Requirements: Docker Desktop (Windows, macOS) or Docker Engine with Compose v2 (Linux). Nothing else.

```bash
git clone https://github.com/OWNER/contextcolony.git && cd contextcolony
docker compose up -d --build
# open http://localhost:8080
```

`OWNER` is a placeholder for the GitHub user or organization hosting the repository.

Or use the bootstrap script, which also creates `.env` with a random database password and waits until the
platform is ready:

```bash
./scripts/bootstrap.sh                                         # macOS, Linux, WSL, Git Bash
powershell -ExecutionPolicy Bypass -File scripts\bootstrap.ps1 # Windows PowerShell
```

Then follow the onboarding wizard in the dashboard: create the admin account and a workspace, optionally configure
an AI provider, register repositories (the bundled demo ecosystem is mounted at `/repos`, for example
`/repos/orders-api`), and create an agent key. Step-by-step guide: [docs/getting-started.md](docs/getting-started.md).

## Screenshots

Screenshots of the dashboard (overview, architecture graph, knowledge explorer, learning center) will be added
with the first release.

## Connect your coding agent

Create an agent key in the dashboard (**Agents**, then **New agent**). The key is shown once.

**Claude Code** (Streamable HTTP):

```bash
claude mcp add --transport http contextcolony http://localhost:8080/mcp \
  --header "Authorization: Bearer $CONTEXTCOLONY_API_KEY"
```

**Claude Code** (stdio through the running container):

```bash
claude mcp add --transport stdio contextcolony -- \
  docker exec -i -e CONTEXTCOLONY_API_KEY="$CONTEXTCOLONY_API_KEY" contextcolony contextcolony-mcp
```

**Codex CLI** (`~/.codex/config.toml`):

```toml
[mcp_servers.contextcolony]
url = "http://localhost:8080/mcp"
bearer_token_env_var = "CONTEXTCOLONY_API_KEY"
```

Then add the instructions from [`integrations/claude-code/CLAUDE.md.template`](integrations/claude-code/CLAUDE.md.template)
or [`integrations/codex/AGENTS.md.template`](integrations/codex/AGENTS.md.template) to your project, so the agent
calls `get_task_context` first and records what it learned at the end. Optional Claude Code lifecycle hooks,
`.mcp.json` examples, PowerShell variants and team-server setup: [integrations/README.md](integrations/README.md).
The dashboard also generates ready-to-copy setup snippets for each agent.

### MCP tools

| Tool | Purpose |
|---|---|
| `get_task_context` | Token-budgeted, cross-repository briefing for a task: affected repositories, relevant code, conventions, prior solutions |
| `get_system_overview`, `get_repository_context` | Ecosystem and repository summaries |
| `search_code`, `search_knowledge` | Hybrid search over code symbols and knowledge |
| `get_repository_relationships`, `get_dependencies`, `get_api_contract` | Graph questions: who calls what, contracts, dependencies |
| `analyze_change_impact` | What else is affected if this endpoint, table, event or file changes |
| `get_business_workflow`, `get_architecture_decisions`, `get_coding_standards`, `get_known_issues`, `get_related_solutions` | Typed engineering memory |
| `propose_knowledge_update`, `submit_task_learning`, `submit_knowledge_feedback`, `report_knowledge_conflict` | Contributions (require the Contribute scope) |

Tools return compact markdown with knowledge ids, provenance (`repo/file:line@sha`), origin and verification markers.
Repository-derived content is fenced and labelled as untrusted data. Full reference: [docs/mcp](docs/mcp/).

## How learning works

```mermaid
flowchart LR
    D[Discover] --> E[Extract] --> V[Validate] --> S[Store] --> R[Retrieve] --> F[Feedback] --> C[Consolidate] --> RE[Reevaluate]
    RE --> R
```

1. **Discover**: repositories are synced (webhooks, schedules, manual) and changed files detected.
2. **Extract**: deterministic analysis produces symbols, graph facts and *Extracted* knowledge (API catalog, data
   model, integrations, dependencies). Optional LLMs add *AI-inferred* summaries. Merged commits are mined for changes.
3. **Validate**: agent and human contributions are sanitized, checked for prompt-injection patterns, their evidence
   checked against indexed files, and deduplicated.
4. **Store**: knowledge is stored with origin (Extracted, AI-inferred, Agent-contributed, Human-authored),
   verification status, confidence, evidence and revision history. The workspace review policy decides whether a
   contribution becomes Active or waits in the review queue.
5. **Retrieve**: hybrid ranking serves the most relevant, most trusted knowledge within a token budget.
6. **Feedback**: agents and engineers mark entries helpful or not; usage is tracked; questions with poor results
   become knowledge gaps.
7. **Consolidate**: scheduled jobs merge duplicates, detect contradictions, recompute rank boosts and apply retention.
8. **Reevaluate**: when the files behind an entry change or disappear, it is flagged NeedsReview or Outdated.

Knowledge from one workspace never leaks into another, and unverified statements are never presented as verified
facts. Details: [docs/learning.md](docs/learning.md).

## Configuration

All settings are environment variables in `.env` (copy from [`.env.example`](.env.example)). The most important:

| Variable | Default | Purpose |
|---|---|---|
| `POSTGRES_PASSWORD` | `colony` | Database password. Change it (the bootstrap script generates one) |
| `CONTEXTCOLONY_PORT` | `8080` | Host port for dashboard, REST API and MCP |
| `CONTEXTCOLONY_BIND_ADDRESS` | `127.0.0.1` | Host interface; `0.0.0.0` exposes it to your network |
| `CONTEXTCOLONY_PUBLIC_URL` | `http://localhost:8080` | Base URL used in links, webhook URLs and agent setup snippets |
| `REPOS_DIR` | `./examples` | Host folder mounted read-only at `/repos` for Local repositories |
| `WORKERS_ENABLED` | `true` | Run the job runner inside the API process |
| `AI_EMBEDDING_PROVIDER` | `builtin` | Embedding provider (`builtin`, `ollama`, `openai`, ...) |
| `AI_SUMMARIZATION_PROVIDER`, `AI_EXTRACTION_PROVIDER` | `none` | Optional LLM operations |
| `AI_MONTHLY_BUDGET_USD` | `10` | Spending limit for paid providers |
| `CONTEXTCOLONY_DOMAIN` | (empty) | Public domain for the production HTTPS override |

Complete reference, including workspace settings and per-repository indexing policies:
[docs/configuration.md](docs/configuration.md).

## AI providers

ContextColony works with **no AI provider at all**: the default `builtin` embedding model (`builtin-hash-v1`,
384 dimensions) runs locally and deterministically, and every LLM-assisted feature has a deterministic fallback.
Providers can be configured per operation (embedding, summarization, extraction, rerank) in `.env` or in the
dashboard (**Settings**, **AI providers**); values saved in the dashboard take precedence.

**Fully local mode** with Ollama, no paid APIs:

```bash
docker compose --profile ollama up -d   # starts Ollama and pulls nomic-embed-text + qwen2.5:3b
```

then set in `.env` (and `docker compose up -d` again):

```dotenv
AI_EMBEDDING_PROVIDER=ollama
AI_EMBEDDING_MODEL=nomic-embed-text
AI_EMBEDDING_DIMENSIONS=768
AI_EMBEDDING_ENDPOINT=http://ollama:11434
AI_SUMMARIZATION_PROVIDER=ollama
AI_SUMMARIZATION_MODEL=qwen2.5:3b
AI_SUMMARIZATION_ENDPOINT=http://ollama:11434
```

Source code is never sent to an external provider unless a workspace explicitly allows it; otherwise the platform
falls back to local models. Details, cloud provider examples, budgets and caching: [docs/ai-providers.md](docs/ai-providers.md).

## Security model

- **Untrusted repositories.** Indexing never executes repository code: no builds, package managers or Git hooks.
  Git runs with hooks disabled.
- **Prompt-injection aware.** Repository- and agent-originated content is sanitized and returned to agents fenced
  and labelled as untrusted data; contributions that look like injection attempts are rejected.
- **Secret detection.** Sensitive files (`.env`, private keys, credential files) are skipped; secrets found in other
  files are redacted before storage.
- **Isolation and permissions.** Workspaces are isolated; users have roles (Viewer, Contributor, Maintainer, Admin);
  agents have scoped keys (Read, Contribute, Review) and optional repository allow-lists. Retrieval is read-only by
  default.
- **Credentials.** Git tokens and AI keys are encrypted at rest (ASP.NET Core Data Protection); agent keys are stored
  hashed and shown once.
- **Auditing and limits.** Contributions, reviews and administrative actions are audit-logged; MCP is authenticated
  and rate-limited.
- **Privacy.** Source code reaches external AI providers only with explicit per-workspace opt-in.

See [SECURITY.md](SECURITY.md) to report a vulnerability and [docs/security.md](docs/security.md) for the full model.

## Deployment

| Target | Guide |
|---|---|
| Local / single machine | [docs/getting-started.md](docs/getting-started.md) |
| Any Docker host (VPS) with HTTPS via Caddy | [deploy/vps/README.md](deploy/vps/README.md), [`docker-compose.prod.yml`](docker-compose.prod.yml) |
| Azure Container Apps + Azure Database for PostgreSQL | [deploy/azure/README.md](deploy/azure/README.md) |
| Behind your own nginx | [deploy/nginx/contextcolony.conf](deploy/nginx/contextcolony.conf) |
| Scaling workers, HTTPS, team setup | [docs/deployment.md](docs/deployment.md) |
| Backups, upgrades, monitoring | [docs/operations.md](docs/operations.md) |

Release images are published to `ghcr.io/OWNER/contextcolony` (amd64 and arm64), where `OWNER` is the GitHub user
or organization publishing the project.

## Documentation

- [Getting started](docs/getting-started.md)
- [Architecture](docs/architecture.md)
- [Learning and trust model](docs/learning.md)
- [Configuration](docs/configuration.md)
- [AI providers](docs/ai-providers.md)
- [Deployment](docs/deployment.md) and [Operations](docs/operations.md)
- [Security](docs/security.md)
- [Troubleshooting](docs/troubleshooting.md)
- [REST API](docs/api/) and [MCP tools](docs/mcp/)
- [Architecture decision records](docs/decisions/)

## Roadmap and current limitations

ContextColony is young (0.x). Known limitations, honestly stated:

- **Language analysis.** C# is analyzed with Roslyn. Other languages use heuristic, pattern-based analyzers that
  cover common frameworks (Express/Fastify-style routes, FastAPI/Flask, Go `net/http`-style handlers, fetch/axios/httpx
  clients, SQL statements). Tree-sitter based parsers are a planned extension ([ADR 0005](docs/decisions/)).
- **Single PostgreSQL.** Everything (vectors, graph, queue) lives in one Postgres instance by design. Very large
  installations may later benefit from read replicas or a dedicated vector index; not needed today.
- **Authentication.** Local accounts with password login and agent API keys. SSO/OIDC is on the roadmap.
- **Builtin embeddings** are deterministic feature-hashing vectors: good for identifiers and keywords, weaker on
  paraphrases than neural models. Use Ollama or a cloud provider for better semantic recall.
- **Change impact** is based on statically discovered relationships; dynamic routing, reflection and runtime
  configuration may be missed.

Planned: tree-sitter analyzers, more Git providers, OIDC sign-in, richer business-workflow extraction, more agent
integrations.

## Contributing

Contributions are welcome: new language analyzers, Git providers, AI providers, retrieval strategies, MCP tools
and agent integrations are all designed as extension points. Start with [CONTRIBUTING.md](CONTRIBUTING.md) and the
[Code of Conduct](CODE_OF_CONDUCT.md).

## License

[MIT](LICENSE). Copyright (c) 2026 ContextColony contributors.
