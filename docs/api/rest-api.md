# ContextColony REST API

Base URL: `{App:PublicUrl}` (default `http://localhost:8080`). All routes are under `/api` unless noted.

## Conventions

- JSON, **camelCase** property names, **enums as strings** (`"Ready"`, `"FullIndex"`), dates ISO-8601 (`DateOnly` as `"2026-12-05"`).
- Errors are RFC 7807 `application/problem+json`: `{ "title", "detail", "status" }`. Validation errors (400) add `errors: { field: [messages] }`.
- Status codes: `400` validation, `401` not authenticated, `403` authenticated but not allowed, `404` not found, `409` conflict (duplicate, business rule), `429` rate limited.

## Authentication

| Caller | Mechanism | Notes |
|---|---|---|
| Dashboard users | HttpOnly cookie `colony.auth` from `POST /api/auth/login` | SameSite=Lax, Secure on HTTPS, 14-day sliding expiry. Never redirects; returns 401/403 JSON. |
| Agents / scripts | `Authorization: Bearer cc_…` (agent API key) | Key belongs to one workspace. Allowed only on routes marked **agent-readable** (🤖) below, and on `/mcp`. |
| Git hosts | Per-repository webhook secret | Only `/api/webhooks/*`. |

**Workspace isolation.** Every `/api/workspaces/{ws}/…` route requires membership in `{ws}` (system admins included) with at least the listed role: `Viewer < Contributor < Maintainer < Admin`. Agent keys must belong to `{ws}`; repository allow-lists of agents are enforced.

**Rate limits.** Login/setup: 10/min per IP (`Auth:LoginRateLimitPerMinute`). MCP: `Mcp:RateLimitPerMinute` (default 120) per agent. Webhooks: 120/min per IP.

All mutating actions are written to the workspace audit log.

```bash
# sign in and keep the cookie
curl -c jar -b jar -X POST http://localhost:8080/api/auth/login \
  -H 'Content-Type: application/json' -d '{"email":"me@acme.io","password":"…"}'
WS=<workspace id from the response>
```

## Setup & auth

| Method | Route | Auth | Body → Response |
|---|---|---|---|
| GET | `/api/setup/status` | anonymous | → `{ needsSetup, version }` |
| POST | `/api/setup` | anonymous, only while no users exist | `{ email, password, displayName, workspaceName }` → `MeDto` (signs in) |
| POST | `/api/auth/login` | anonymous | `{ email, password }` → `MeDto` |
| POST | `/api/auth/logout` | any | → 204 |
| GET | `/api/auth/me` | cookie | → `MeDto` (401 if anonymous) |

`MeDto = { user: { id, email, displayName, isAdmin }, workspaces: [{ id, name, slug, role }] }`. Passwords: 8–256 chars.

```bash
curl -X POST http://localhost:8080/api/setup -H 'Content-Type: application/json' -c jar \
  -d '{"email":"admin@acme.io","password":"change-me-please","displayName":"Admin","workspaceName":"Acme"}'
```

Unattended alternative: set `Auth__BootstrapAdminEmail` and `Auth__BootstrapAdminPassword`; on first start an admin and a `Default` workspace are created.

## System & settings (system admin unless noted)

| Method | Route | Body → Response |
|---|---|---|
| GET | `/api/system/info` (any signed-in user) | → `{ version, publicUrl, mcpUrl, workersEnabled, stdioCommand }` |
| GET / PUT | `/api/settings/ai` | `AiSettings` ↔ `AiSettings` (providers: `builtin, ollama, openai, azure-openai, anthropic, gemini, openai-compatible, none`) |
| POST | `/api/settings/ai/test` | `{ operation: "Embedding"|"Summarization"|"Extraction"|"Rerank", config: AiProviderConfig }` → `{ ok, message }` |
| GET | `/api/settings/ai/usage?days=30` | → `AiUsageSummary` |
| GET | `/api/credentials` | → `[{ id, workspaceId, name, kind, hint, createdAt }]` (values are never returned) |
| POST | `/api/credentials` | `{ name, kind: "GitToken"|"AiApiKey"|"WebhookSecret", value, workspaceId? }` → `CredentialDto` |
| DELETE | `/api/credentials/{id}` | → 204 |
| GET | `/api/users` | → `[{ id, email, displayName, isAdmin, createdAt, lastLoginAt }]` |

Secrets are encrypted with ASP.NET Core Data Protection (keys stored in the database) and only a hint (`••••abcd`) is shown.

## Workspaces

| Method | Route | Role | Body → Response |
|---|---|---|---|
| GET | `/api/workspaces` | signed in | → `WorkspaceDto[] = { id, name, slug, description, role, settings, createdAt }` (only your memberships) |
| POST | `/api/workspaces` | signed in | `{ name, description? }` → `WorkspaceDto` (you become Admin) |
| PUT | `/api/workspaces/{ws}` | Admin | `{ name, description, settings: WorkspaceSettings }` → `WorkspaceDto` |
| DELETE | `/api/workspaces/{ws}` | Admin | → 204 (deletes all workspace data) |
| GET | `/api/workspaces/{ws}/members` | Viewer | → `[{ userId, email, displayName, role }]` |
| POST | `/api/workspaces/{ws}/members` | Admin | `{ email, displayName?, password?, role }` (creates the user if needed; password required then) |
| PUT | `/api/workspaces/{ws}/members/{userId}` | Admin | `{ role }` (last admin cannot be demoted) |
| DELETE | `/api/workspaces/{ws}/members/{userId}` | Admin | → 204 |
| GET | `/api/workspaces/{ws}/audit?limit=100` | Maintainer | → `[{ id, actorType, actor, action, targetType, targetId, details, createdAt }]` |

`WorkspaceSettings = { reviewPolicy: "ManualReview"|"AutoAcceptWithEvidence"|"AutoAcceptTrusted", autoAcceptMinConfidence, defaultContextTokenBudget, telemetryRetentionDays, rejectedKnowledgeRetentionDays, allowSourceToExternalProviders, consolidationIntervalMinutes }`.

## Overview

| Method | Route | Role |
|---|---|---|
| GET | `/api/workspaces/{ws}/stats` 🤖 | Viewer → `OverviewStatsDto` |
| GET | `/api/workspaces/{ws}/overview` 🤖 | Viewer → `SystemOverviewDto` |

`OverviewStatsDto` fields: `repositories, readyRepositories, agents, activeAgents24h, files, symbols, knowledgeEntries` (Active + NeedsReview), `knowledgeByStatus` (every status, zero-filled), `crossRepoRelationships` (graph edges whose endpoints belong to different repositories), `graphNodes, graphEdges, openConflicts, pendingReview` (Proposed + NeedsReview), `retrievals24h, retrievals7d` (tool invocations), `tokensServed7d`, `aiCostMonthUsd, aiBudgetUsd, indexingHealth[], knowledgeGrowth[]` (30 days, cumulative active entries), `contributions[]` (30 days, agent + human knowledge per day), `retrievalActivity[]` (30 days, tool invocations per day), `recentJobs[]` (10). Series are `[{ day, value }]`, exactly 30 points ending today (UTC).

## Repositories

| Method | Route | Role | Body → Response |
|---|---|---|---|
| GET | `/repositories` 🤖 | Viewer | → `RepositorySummaryDto[]` |
| POST | `/repositories` | Maintainer | `{ name, provider: "Local"|"GitHub"|"AzureDevOps"|"Git", source, branch?, token?, credentialId?, policy? }` → `RepositorySummaryDto` (201; enqueues a FullIndex job) |
| GET | `/repositories/{id}` 🤖 | Viewer | → `{ repository, profile, policy, webhookUrl, hasWebhookSecret, recentJobs, relationships }` |
| PUT | `/repositories/{id}` | Maintainer | `{ branch?, policy?, token?, credentialId? }` → `RepositorySummaryDto` (branch change → FullIndex) |
| DELETE | `/repositories/{id}` | Maintainer | → 204 |
| POST | `/repositories/{id}/sync` | Contributor | → `JobDto` (IncrementalIndex) |
| POST | `/repositories/{id}/reindex` | Contributor | → `JobDto` (FullIndex) |
| POST | `/repositories/{id}/webhook-secret` | Maintainer | → `{ secret, url }` (secret shown once; rotating invalidates the old one) |
| GET | `/repositories/{id}/files?search=&page=1&pageSize=50` 🤖 | Viewer | → `PagedResult<{ id, path, language, sizeBytes, lineCount, commitSha, secretsRedacted, indexedAt }>` |
| GET | `/repositories/{id}/symbols?search=&kind=&page=1&pageSize=50` 🤖 | Viewer | → `PagedResult<{ id, kind, name, fullyQualifiedName, filePath, startLine, endLine, signature }>` |
| GET | `/repositories/{id}/context` 🤖 | Viewer | → `RepositoryContextDto` |

(All relative to `/api/workspaces/{ws}`.)

Validation rules:
- `name`: 1–100 chars, letters/digits/space/`._-`, unique per workspace.
- `Local` sources must be absolute paths **under an allowed root** (`Storage:AllowedLocalRoots`, default `/repos` — the read-only mount in docker-compose). `..` segments are rejected.
- Remote sources must be `http(s)` URLs **without embedded credentials** — pass `token` instead (stored encrypted as a `GitToken` credential).
- `branch` may not start with `-` or contain `..`, spaces or revision syntax.
- Sync/reindex are idempotent: if a job for the repository is already queued or running, that job is returned.
- Deleting a repository cancels its jobs, removes its graph nodes/edges, files and symbols, removes it from agent allow-lists, and marks its knowledge **Outdated** (revision reason "repository removed") rather than deleting it.

```bash
curl -b jar -X POST http://localhost:8080/api/workspaces/$WS/repositories -H 'Content-Type: application/json' \
  -d '{"name":"orders-api","provider":"Local","source":"/repos/orders-api"}'
curl -b jar -X POST http://localhost:8080/api/workspaces/$WS/repositories -H 'Content-Type: application/json' \
  -d '{"name":"billing","provider":"GitHub","source":"https://github.com/acme/billing.git","branch":"main","token":"ghp_…"}'
```

## Jobs

| Method | Route | Role |
|---|---|---|
| GET | `/jobs?status=&repositoryId=&limit=50` 🤖 | Viewer → `JobDto[]` |
| POST | `/jobs/{id}/cancel` | Contributor → `JobDto` (409 if already finished) |

`JobDto = { id, repositoryId, repositoryName, kind, status, trigger, progress, message, error, attempts, stats (object|null), createdAt, startedAt, completedAt }`.

## Graph & impact

| Method | Route | Role |
|---|---|---|
| GET | `/graph?repositoryIds=a,b&kinds=Endpoint,Table&search=&repositoryLevelOnly=false` 🤖 | Viewer → `GraphDto` |
| GET | `/relationships` 🤖 | Viewer → `RelationshipDto[]` |
| POST | `/impact` 🤖 | Viewer; `ImpactRequest { target, changeDescription?, repository?, maxDepth }` → `ImpactDto` |

## Knowledge & learning

| Method | Route | Role | Body → Response |
|---|---|---|---|
| GET | `/knowledge?query=&types=&statuses=&repositoryId=&page=1&pageSize=25` 🤖 | Viewer | → `PagedResult<KnowledgeSummaryDto>` (`types`/`statuses` comma-separated) |
| GET | `/knowledge/{id}` 🤖 | Viewer | → `KnowledgeDetailDto` |
| POST | `/knowledge` | Contributor | `ProposeKnowledgeRequest` → `ProposeKnowledgeResult` (origin HumanAuthored) |
| PUT | `/knowledge/{id}` | Contributor | `EditKnowledgeRequest { title, content, tags?, type?, reason? }` → `KnowledgeSummaryDto` |
| POST | `/knowledge/{id}/review` | Maintainer | `{ action: approve|reject|verify|dispute|invalidate|restore, reason? }` → `KnowledgeSummaryDto` |
| POST | `/knowledge/{id}/feedback` | Viewer | `{ helpful, comment? }` → 204 |
| GET | `/learning/stats?days=30` 🤖 | Viewer | → `LearningStatsDto` |
| GET | `/learning/timeline?limit=100` 🤖 | Viewer | → `LearningTimelineItemDto[]` |
| GET | `/learning/review-queue` | Viewer | → `KnowledgeSummaryDto[]` (Proposed + NeedsReview, max 200) |
| POST | `/learning/consolidate` | Maintainer | → `JobDto` |
| GET | `/conflicts?status=Open` 🤖 | Viewer | → `ConflictDto[]` |
| POST | `/conflicts` | Contributor | `{ knowledgeEntryId, kind: Contradiction|Duplicate|Outdated|Incorrect, description, otherEntryId? }` → `ConflictDto` |
| POST | `/conflicts/{id}/resolve` | Maintainer | `{ resolution, action: keep-both|keep-entry|keep-other|merge|dismiss }` → `ConflictDto` |
| GET | `/gaps` 🤖 | Viewer | → `GapDto[]` |

## Playground / search

| Method | Route | Body → Response |
|---|---|---|
| POST | `/search/code` 🤖 | `{ query, limit?, kinds?, languages?, repositoryIds? }` → `CodeHitDto[]` |
| POST | `/search/knowledge` 🤖 | `{ query, limit?, types?, includeProposed?, includeOutdated? }` → `KnowledgeHitDto[]` |
| POST | `/task-context` 🤖 | `TaskContextRequest { task, repositoryHints?, fileHints?, maxTokens? }` → `TaskContextDto` |

Role: Viewer. Calls are recorded as tool invocations with channel `playground` (users) or `rest` (agent keys).

```bash
curl -b jar -X POST http://localhost:8080/api/workspaces/$WS/task-context -H 'Content-Type: application/json' \
  -d '{"task":"Add order cancellation and notify billing","maxTokens":4000}'
```

## Agents

| Method | Route | Role | Body → Response |
|---|---|---|---|
| GET | `/agents` | Viewer | → `AgentDto[] = { id, name, kind, keyPrefix, scopes, repositoryAllowList, revoked, createdAt, lastSeenAt, invocations7d, contributions }` |
| POST | `/agents` | Maintainer | `{ name, kind: ClaudeCode|Codex|Other, scopes: ["Read","Contribute","Review"], repositoryAllowList?: Guid[] }` → `{ agent, apiKey }` (**key shown once**; `Read` always included) |
| PUT | `/agents/{id}` | Maintainer | `{ name?, scopes?, repositoryAllowList? }` → `AgentDto` |
| DELETE | `/agents/{id}` | Maintainer | → 204 (revokes; record kept for attribution) |
| GET | `/agents/activity?agentId=&limit=100` | Viewer | → `ToolInvocationDto[]` |
| GET | `/agents/tool-usage?days=7` | Viewer | → `[{ tool, count, avgDurationMs, avgTokens }]` |
| GET | `/agents/{id}/setup` | Viewer | → `{ claudeCodeHttp, claudeCodeStdio, codexToml, mcpJson, claudeMd }` (placeholder `<YOUR_API_KEY>`) |

API keys: `cc_` + 40 random URL-safe characters. Only the SHA-256 hash and the first 10 characters (`keyPrefix`) are stored.

```bash
curl -H "Authorization: Bearer $CONTEXTCOLONY_API_KEY" http://localhost:8080/api/workspaces/$WS/repositories
```

## Webhooks (no cookie; secret-verified)

Generate a secret first: `POST /api/workspaces/{ws}/repositories/{id}/webhook-secret` → `{ secret, url }`.

| Route | Verification | Triggers |
|---|---|---|
| `POST /api/webhooks/github/{repositoryId}` | `X-Hub-Signature-256: sha256=HMAC_SHA256(secret, body)` | `ping` (→ pong), `push` to the configured branch, `pull_request` closed+merged into it |
| `POST /api/webhooks/azure-devops/{repositoryId}` | Basic-auth password or `?secret=` | `git.push` touching the branch, `git.pullrequest.merged` into it |
| `POST /api/webhooks/generic/{repositoryId}` | `X-Colony-Secret: <secret>` | any POST |

Responses: `202 { queued: true, jobId }`, `200 { queued: false, reason }` (irrelevant event), `401` bad signature/secret, `403` webhooks not enabled, `400` malformed JSON. Comparisons are constant-time.

```bash
curl -X POST http://localhost:8080/api/webhooks/generic/$REPO -H "X-Colony-Secret: $SECRET"
```

## Health, realtime, MCP

- `GET /health/live` — process is up. `GET /health/ready` — database reachable.
- SignalR hub `/hubs/events` (cookie or agent key). Invoke `JoinWorkspace(workspaceId)` (membership verified); receive `"event"` messages `{ type, workspaceId, payload, at }` with `type` ∈ `job.updated, repository.updated, knowledge.changed, conflict.changed, agent.activity, stats.changed`. Events published by any process (API, workers, stdio MCP) travel through Postgres `NOTIFY colony_events`. Payloads larger than ~7.5 KB are reduced to their scalar fields plus `truncated: true` — refetch via REST.
- MCP Streamable HTTP at `/mcp` — see [docs/mcp/tools.md](../mcp/tools.md) and [docs/mcp/clients.md](../mcp/clients.md).

## Configuration keys (Api)

| Key | Default | Purpose |
|---|---|---|
| `ConnectionStrings:Colony` | `Host=localhost;Port=5432;…` | PostgreSQL |
| `App:PublicUrl` | `http://localhost:8080` | Used in MCP/webhook URLs and setup snippets |
| `App:DevCorsOrigins` | `[]` (dev: `http://localhost:5173`) | CORS for the Vite dev server only |
| `App:TrustAllProxies` | `true` | Honour `X-Forwarded-*` from any proxy |
| `Database:AutoMigrate` | `true` (Worker: `false`) | Apply EF migrations at startup |
| `Workers:Enabled` | `true` | Run background jobs inside the API |
| `Storage:AllowedLocalRoots` | `["/repos"]` | Allowed roots for Local repositories |
| `Auth:BootstrapAdminEmail` / `Auth:BootstrapAdminPassword` | empty | Unattended first admin |
| `Auth:LoginRateLimitPerMinute` | `10` | Login/setup limit per IP |
| `Mcp:RateLimitPerMinute` | `120` | MCP limit per agent |
| `Logging:Json` | `false` | Compact JSON console logs |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | unset | Enables OTLP export of traces/metrics |
