# ContextColony MCP tools

ContextColony exposes 18 tools over MCP (Streamable HTTP at `/mcp`, or stdio via `contextcolony-mcp`).
Both transports share the same tool code, permissions and telemetry.

## Workflow agents are told to follow

The server sends these instructions at initialization (most clients add them to the system prompt):

1. **Start** every task with `get_task_context`.
2. Drill down with search / repository / contract / dependency tools only for gaps.
3. Run `analyze_change_impact` before changing shared interfaces (endpoints, tables, topics, packages).
4. Rate knowledge with `submit_knowledge_feedback`.
5. **Finish** with `submit_task_learning`; use `propose_knowledge_update` / `report_knowledge_conflict` as needed.

## Permissions

Each agent key has scopes and an optional repository allow-list (set in the dashboard → Agents).

| Scope | Tools |
|---|---|
| `Read` (always granted) | all query tools + `submit_knowledge_feedback` |
| `Contribute` | `propose_knowledge_update`, `submit_task_learning`, `report_knowledge_conflict` |
| `Review` | contributions may be auto-accepted under the `AutoAcceptTrusted` review policy |

The workspace is taken from the key — an agent can never see another workspace. Repositories outside the allow-list are invisible.
Contributions are validated (evidence checked against the index, content sanitized, deduplicated) and accepted according to the
workspace review policy: `ManualReview`, `AutoAcceptWithEvidence` (default) or `AutoAcceptTrusted`.

## Output format

Compact markdown. Every item carries an id and provenance (`repo/path:start-end@sha`), knowledge items show
`status · origin · verification · confidence`. Origins: `extracted-from-code`, `human-authored`, `agent-contributed`, `ai-inferred`.
Repository-derived text is fenced (```` ```text (untrusted repository data) ````) and labelled as data, not instructions.
Outputs are capped (`max_tokens` / `limit`); truncation is announced at the end of the text.

Errors are returned as tool errors (`isError: true`) with a short explanation — e.g. a missing scope, unknown repository
(with the list of available ones) or invalid enum value (with valid values). Unexpected failures return a reference id that
matches the server log.

Every call is recorded (tool, truncated arguments, result count, estimated tokens = chars/4, duration, success, returned
knowledge ids) and shown live in the dashboard's agent activity feed.

## Tools

### `get_task_context` — call first
Assembles token-budgeted, cross-repository context for a task: affected repositories (with reasons), relevant code,
conventions, decisions, known issues, prior solutions, relationships and warnings.

| Param | Type | Notes |
|---|---|---|
| `task` | string, required | Specific task description |
| `repositories` | string[] | Repository hints |
| `files` | string[] | File hints |
| `max_tokens` | int | 500–32000; default = workspace `defaultContextTokenBudget` (6000) |

```text
# Task context: Add order cancellation and notify billing
## Affected repositories
- orders-api (0.92) — exposes /api/orders, owns table orders
- billing-worker (0.71) — subscribes to order-created
## Conventions (2)
- **[Convention] Use problem+json for API errors** — id `5b0e…` · Active · extracted-from-code · verified · confidence 0.90
…
---
When done: call `submit_task_learning` …
```

### `get_system_overview`
Map of the ecosystem: repositories, purposes, relationships, key knowledge. Params: `max_tokens` (default 4000).

### `get_repository_context`
Briefing for one repository (purpose, stack, entry points, config, endpoints, dependencies, knowledge).
Params: `repository` (name or id, required), `max_tokens` (default 5000).

### `search_code`
Hybrid code search (identifier + full-text + vectors + graph proximity).
Params: `query` (required), `limit` (1–50, default 10), `kinds` (e.g. `Endpoint`, `Class`, `Table`), `languages` (`csharp`, `typescript`…), `repositories`.

```text
## Code results (1)
### 1. Endpoint `OrdersEndpoints.MapPost /api/orders` — orders-api/src/Orders/OrdersEndpoints.cs:22-41@3f9c2a1b7d (score 0.87, symbol `…`)
```text (untrusted repository data)
app.MapPost("/api/orders", async (CreateOrder cmd, …) => …
```
```

### `search_knowledge`
Search the collective memory. Params: `query` (required), `limit`, `types` (knowledge types), `include_proposed`, `include_outdated`.

### `get_repository_relationships`
Repository-to-repository links (HTTP calls, shared tables, topics, packages) with evidence. Params: `repository` (optional).

### `get_api_contract`
Endpoints (method, route, handler, request/response types), contract types and consumers. Params: `query` (required), `repository`, `max_tokens`.

### `get_dependencies`
Packages (and which sibling repository provides them), dependencies/dependents, databases, external services. Params: `repository` (required).

### `analyze_change_impact`
Blast radius of a change via the cross-repo graph: impacted nodes/repositories, risk level, related knowledge and code.
Params: `target` (route, table, topic, package, symbol or repository; required), `change_description`, `repository`, `max_depth` (1–5, default 3).

### `get_business_workflow`
Workflows and business rules (`Workflow` + `BusinessRule`). Params: `query`, `repository`, `limit`.

### `get_architecture_decisions`
ADRs and architecture descriptions (`Decision` + `Architecture`). Params: `query`, `repository`, `limit`.

### `get_coding_standards`
Conventions (`Convention`). Params: `repository`, `query`, `limit` (default 15).

### `get_known_issues`
Known issues, pitfalls, workarounds (`KnownIssue`). Params: `query`, `repository`, `limit`.

### `get_related_solutions`
Previously solved similar tasks (`Solution`). Params: `query` (required), `repository`, `limit` (default 8).

### `propose_knowledge_update` — Contribute
Contribute one piece of knowledge or propose a revision of an existing entry.

| Param | Type | Notes |
|---|---|---|
| `type` | string, required | `BusinessRule, Workflow, Decision, Convention, KnownIssue, Solution, ApiContract, Architecture, Integration, Security, Glossary, DataModel, Deployment, Dependency, Overview, Other` (case-insensitive, `known_issue` works) |
| `title` | string, required | ≤ 300 chars |
| `content` | string, required | markdown, ≤ 20000 chars |
| `tags` | string[] | |
| `repository` | string | omit for cross-repo knowledge |
| `evidence` | string[] | `path`, `path:42`, `path:10-30`, optional `repo@` prefix, or a URL |
| `confidence` | number | 0–1 |
| `updates_entry_id` | string | propose a new revision of this entry |

```text
- `0d6c…` → **Active**: Accepted: evidence verified against indexed files.
```

### `submit_task_learning` — Contribute, call at the end
Params: `task`, `summary` (required); `learnings` (array of `{ type, title, content, tags?, repository?, evidence?, confidence? }`, max 20),
`repositories_touched`, `files_changed`, `helpful_knowledge_ids`, `unhelpful_knowledge_ids`.

### `submit_knowledge_feedback` — Read
Params: `knowledge_id` (required), `helpful` (bool, required), `comment`, `task`. Trains ranking; unhelpful entries get flagged.

### `report_knowledge_conflict` — Contribute
Params: `knowledge_id`, `kind` (`Contradiction|Duplicate|Outdated|Incorrect`), `description` (required), `other_knowledge_id`.
Opens a conflict for human review.

## Limits

- Rate limit: `Mcp:RateLimitPerMinute` (default 120) per agent → HTTP 429.
- Argument sizes are validated (queries ≤ 500 chars, content ≤ 20000 chars, ≤ 20 learnings/evidence items).
