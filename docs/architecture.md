# Architecture

ContextColony is a single .NET 10 application backed by a single PostgreSQL database (with the
`pgvector` and `pg_trgm` extensions). It indexes many repositories, builds a cross-repository knowledge
graph and a persistent engineering memory, and serves that knowledge to AI coding agents over MCP and to
humans through a React dashboard.

This document describes the layers, the runtime topology, the data model, the indexing pipeline, how
cross-repository relationships are resolved, how retrieval ranks results, and the background job and
event systems. Design decisions are recorded in [`docs/decisions/`](decisions/README.md).

- [Layers](#layers)
- [Runtime topology](#runtime-topology)
- [Data model](#data-model)
- [Indexing pipeline](#indexing-pipeline)
- [Graph keys and cross-repository resolution](#graph-keys-and-cross-repository-resolution)
- [Retrieval and ranking](#retrieval-and-ranking)
- [Job queue](#job-queue)
- [Real-time events](#real-time-events)
- [MCP server](#mcp-server)
- [Extensibility points](#extensibility-points)

## Layers

The solution follows Clean Architecture. Dependencies point inwards: the domain knows nothing about
persistence, HTTP or AI providers.

```mermaid
flowchart TB
    subgraph Hosts
        API["ContextColony.Api<br/>REST + SignalR + MCP HTTP + dashboard"]
        WORKER["ContextColony.Worker<br/>background jobs"]
        STDIO["ContextColony.McpStdio<br/>contextcolony-mcp (stdio)"]
    end
    MCP["ContextColony.Mcp<br/>MCP tool definitions"]
    INFRA["ContextColony.Infrastructure<br/>EF Core / Postgres, git, analyzers, AI providers,<br/>retrieval, learning, job queue, events"]
    APP["ContextColony.Application<br/>interfaces, DTOs, ActorContext, GraphKeys"]
    DOMAIN["ContextColony.Domain<br/>entities, enums"]

    API --> MCP
    STDIO --> MCP
    API --> INFRA
    WORKER --> INFRA
    STDIO --> INFRA
    MCP --> APP
    INFRA --> APP
    APP --> DOMAIN
```

| Project | Responsibility |
| --- | --- |
| `ContextColony.Domain` | Entities (`Workspace`, `Repository`, `CodeSymbol`, `KnowledgeEntry`, `GraphNode`, `IndexingJob`, ...) and enums (statuses, origins, kinds). No dependencies besides `Pgvector` for the vector type. |
| `ContextColony.Application` | Contracts: service interfaces (`IGitService`, `ILanguageAnalyzer`, `IRetrievalService`, `ILearningService`, `IEmbeddingService`, ...), DTOs, `ActorContext` (who is acting and what they may see), `GraphKeys` (canonical node keys). |
| `ContextColony.Infrastructure` | Implementations: `ColonyDbContext` (EF Core + Npgsql, snake_case naming), git CLI access, language analyzers, secret scanning, AI provider adapters, hybrid retrieval, task-context assembly, impact analysis, the learning lifecycle, the Postgres job queue and event publisher. |
| `ContextColony.Mcp` | MCP tool definitions shared by both MCP transports. |
| `ContextColony.Api` | ASP.NET Core host: REST API under `/api`, SignalR hub `/hubs/events`, MCP Streamable HTTP at `/mcp`, health checks (`/health/live`, `/health/ready`), and the compiled dashboard (static files). Applies database migrations on startup and, when `Workers:Enabled=true`, also runs the background job runner. |
| `ContextColony.Worker` | Headless host that runs only the background job runner and schedulers, for scaling indexing horizontally. |
| `ContextColony.McpStdio` | Console host (`contextcolony-mcp`) that speaks MCP over stdio, authenticating with `CONTEXTCOLONY_API_KEY`. |
| `web/` | React + TypeScript dashboard (Vite), served by the API from `wwwroot`. |

Each infrastructure area registers its own services (`AddColonyIndexing`, `AddColonyAi`,
`AddColonyKnowledge`, `AddColonyEvents`) from a single entry point, `AddColonyInfrastructure`, which every
host calls. Background services are registered separately through `AddColonyWorkers`, so a host opts in
to running jobs.

## Runtime topology

One container image contains all three hosts. The default (and smallest) deployment is two containers:
the application and PostgreSQL.

```mermaid
flowchart LR
    subgraph Clients
        CC["Claude Code / Codex CLI /<br/>any MCP client"]
        BROWSER["Browser (dashboard)"]
        GIT["GitHub / Azure DevOps /<br/>generic Git webhooks"]
    end
    subgraph Image["contextcolony image"]
        APIH["Api host<br/>REST, SignalR, /mcp,<br/>embedded job runner (optional)"]
        WK["Worker host(s)<br/>(optional, scale-out)"]
        ST["contextcolony-mcp<br/>(stdio, via docker exec)"]
    end
    PG[("PostgreSQL 17<br/>pgvector + pg_trgm")]
    AI["AI providers (optional)<br/>Ollama / OpenAI / ..."]
    FS[("/data/repos<br/>clone cache")]
    REPOS[("/repos (read-only)<br/>local repositories")]

    CC -- "Streamable HTTP + Bearer key" --> APIH
    CC -- "stdio" --> ST
    BROWSER -- "HTTPS, cookie auth,<br/>WebSockets" --> APIH
    GIT -- "webhooks" --> APIH
    APIH --> PG
    WK --> PG
    ST --> PG
    APIH -. "LISTEN/NOTIFY" .- WK
    APIH --> FS
    WK --> FS
    APIH --> REPOS
    WK --> REPOS
    APIH -.-> AI
    WK -.-> AI
```

- **PostgreSQL is the only stateful dependency.** It stores metadata, code symbols, vectors, full-text
  indexes, the knowledge graph, the job queue, AI usage and cache, audit logs and the ASP.NET Data
  Protection key ring. See [ADR 0001](decisions/0001-postgres-for-everything.md).
- **Repositories on disk are a cache.** Remote repositories are cloned into `Storage:RepositoriesPath`
  (`/data/repos` in the container). Local repositories are read from a read-only mount (`/repos` in the
  bundled compose file). Losing the clone cache only costs a re-clone.
- **Workers are optional.** By default the API process runs the job runner (`Workers:Enabled=true`). For
  larger installations, run one or more `ContextColony.Worker` containers (compose profile `scale`) and
  optionally disable the embedded runner. Jobs are claimed with `FOR UPDATE SKIP LOCKED`, so any number of
  runners can coexist. See [deployment](deployment.md).
- **AI providers are optional.** The default embedding model is built in and runs in-process; LLMs are
  only used when configured. See [AI providers](ai-providers.md).

## Data model

All tables use snake_case names (`code_symbols.workspace_id`). Every row that holds repository-derived
or learned data carries a `workspace_id`; workspaces are the isolation boundary.

```mermaid
erDiagram
    WORKSPACES ||--o{ WORKSPACE_MEMBERS : has
    USERS ||--o{ WORKSPACE_MEMBERS : "belongs to"
    WORKSPACES ||--o{ AGENTS : issues
    WORKSPACES ||--o{ CREDENTIALS : "stores (or global)"
    WORKSPACES ||--o{ REPOSITORIES : contains
    REPOSITORIES ||--o{ SOURCE_FILES : has
    SOURCE_FILES ||--o{ CODE_SYMBOLS : defines
    WORKSPACES ||--o{ KNOWLEDGE_ENTRIES : remembers
    KNOWLEDGE_ENTRIES ||--o{ KNOWLEDGE_EVIDENCE : "supported by"
    KNOWLEDGE_ENTRIES ||--o{ KNOWLEDGE_REVISIONS : "history"
    KNOWLEDGE_ENTRIES ||--o{ KNOWLEDGE_FEEDBACK : rated
    KNOWLEDGE_ENTRIES ||--o{ KNOWLEDGE_CONFLICTS : disputed
    WORKSPACES ||--o{ KNOWLEDGE_GAPS : "unanswered questions"
    WORKSPACES ||--o{ GRAPH_NODES : graph
    GRAPH_NODES ||--o{ GRAPH_EDGES : "source/target"
    WORKSPACES ||--o{ JOBS : queues
    WORKSPACES ||--o{ TOOL_INVOCATIONS : telemetry
    WORKSPACES ||--o{ AUDIT_LOGS : audit

    REPOSITORIES {
        uuid id
        string provider "Local | GitHub | AzureDevOps | Git"
        string source "clone URL or /repos/... path"
        string branch
        string status "Pending | Syncing | Indexing | Ready | Error"
        string last_indexed_commit
        jsonb policy "globs, size limit, sync, secrets"
        jsonb profile "languages, frameworks, entry points"
    }
    CODE_SYMBOLS {
        uuid id
        string kind "Class, Method, Endpoint, Table, ..."
        string fully_qualified_name
        int start_line
        text content "secrets redacted"
        jsonb metadata "http method, route, table"
        tsvector search_vector "generated"
        vector embedding
        string embedding_model
    }
    KNOWLEDGE_ENTRIES {
        uuid id
        string type "Architecture, Decision, KnownIssue, ..."
        string status "Proposed, Active, NeedsReview, ..."
        string origin "Extracted, AiInferred, AgentContributed, HumanAuthored"
        string verification "Unverified, Verified, Disputed"
        float confidence
        float rank_boost
        string source_key "stable key for extracted entries"
        tsvector search_vector "generated"
        vector embedding
        string embedding_model
    }
    GRAPH_NODES {
        uuid id
        string key "endpoint:GET /api/orders/{}"
        string kind
        uuid repository_id "owner, if any"
    }
    GRAPH_EDGES {
        uuid source_node_id
        uuid target_node_id
        string kind "Exposes, Calls, Reads, Publishes, ..."
        uuid produced_by_repository_id
        string evidence_file_path
    }
    JOBS {
        uuid id
        string kind
        string status
        string idempotency_key "unique while Queued/Running"
        int attempts
        timestamptz run_after
    }
```

Other tables: `system_settings` (global settings such as the AI configuration, stored as JSON),
`ai_usage` (token and cost accounting per operation), `ai_cache` (embedding and completion cache keyed by
a hash of provider, model and input), and the Data Protection key table.

Notable column conventions:

- **Search columns.** `code_symbols` and `knowledge_entries` have a generated `search_vector tsvector`
  column (GIN-indexed) for full-text search, and `code_symbols.name` has a trigram GIN index for fuzzy
  identifier matching.
- **Vectors.** `embedding` is a `vector` column without a fixed dimension, paired with `embedding_model`.
  Similarity queries always filter on `embedding_model = @model` and `vector_dims(embedding) = @dims`, so
  vectors produced by different models are never compared. Switching embedding models is therefore safe;
  old vectors are simply ignored until they are re-embedded (see [AI providers](ai-providers.md)).
- **Provenance.** Knowledge evidence records repository, file path, line range, commit SHA, an excerpt,
  the file content hash at capture time and whether the reference was verified against the index.
- **Immutable history.** Every change to a knowledge entry writes a `knowledge_revisions` row.

## Indexing pipeline

Indexing is performed by background jobs (`FullIndex`, `IncrementalIndex`). It never executes repository
code: no build scripts, no package managers, no git hooks. Analyzers are pure functions over file text.

```mermaid
flowchart TD
    A["Sync<br/>git CLI clone/fetch + reset<br/>or validate local folder"] --> B["List files<br/>(git ls-files or directory walk)"]
    B --> C["Apply indexing policy<br/>include/exclude globs, max file size"]
    C --> D{"Sensitive file?<br/>(.env, keys, credentials)"}
    D -- yes --> SKIP["Skip"]
    D -- no --> E["Secret scanning<br/>redact inline secrets"]
    E --> F["Language detection"]
    F --> G["Language analyzers<br/>Roslyn (C#), heuristic analyzers<br/>(TS/JS, Python, Go, Java, SQL, config, docs...)"]
    G --> H["Code symbols<br/>(structural units)"]
    G --> I["Graph facts<br/>(exposes, calls, reads, publishes...)"]
    G --> J["Repository profile hints<br/>(frameworks, packages, entry points)"]
    H --> K["Embeddings<br/>(batched, cached)"]
    I --> L["Graph upsert<br/>edges replaced per repository"]
    J --> M["Repository profile"]
    K --> N["Knowledge extraction<br/>overview, API catalog, data model,<br/>dependencies, integrations"]
    L --> N
    M --> N
    N --> O["Learn from new commits"]
    O --> P["Reevaluate knowledge<br/>whose evidence changed"]
```

1. **Sync.** For GitHub, Azure DevOps and generic Git repositories the git CLI clones or fetches the
   configured branch into the clone cache (see [ADR 0002](decisions/0002-git-cli-over-libgit2.md)). Local
   repositories are read in place; they may be plain folders rather than git repositories, in which case a
   synthetic head (`local-<hash>`) is computed from the file list and content.
2. **File selection.** The repository's indexing policy (`IncludeGlobs`, `ExcludeGlobs`, `MaxFileSizeKb`)
   filters the file list. The default exclusions skip dependency and build output folders (`node_modules`,
   `bin`, `obj`, `dist`, `vendor`, `.venv`, lock files, minified bundles).
3. **Secret handling.** Files that should never be indexed (environment files, private keys, credential
   stores) are skipped entirely. Remaining files are scanned and detected secrets are replaced with
   redaction markers before anything is stored or embedded; the file is flagged `secrets_redacted`.
4. **Analysis.** Each file is routed to the analyzers that accept it. C# uses Roslyn syntax trees; other
   languages use purpose-built heuristic analyzers (see
   [ADR 0005](decisions/0005-heuristic-parsers-plus-roslyn.md)). Analyzers emit:
   - **symbols**: classes, interfaces, functions, methods, endpoints, tables, stored procedures, events,
     message contracts, configuration sections, UI components, documentation sections. Symbols are the
     retrieval unit for code; files are not blindly split into fixed-size chunks.
   - **graph facts**: typed relationships with evidence (file, line, snippet) and a confidence.
   - **profile hints**: languages, frameworks, entry points, declared and published packages,
     databases, external integrations.
5. **Embeddings.** Symbol content is embedded in batches through `IEmbeddingService`, which applies the
   configured provider, privacy policy, cache and budget.
6. **Knowledge extraction.** Deterministic knowledge (`Origin = Extracted`) is generated or updated for
   the repository: overview, API catalog, data model, dependencies and integrations. Extracted entries
   have a stable `source_key`, so re-indexing updates them instead of creating duplicates. If an LLM is
   configured and allowed, it can add summaries (`Origin = AiInferred`).
7. **Commit learning and reevaluation.** New commits (especially merges) are turned into change knowledge,
   and knowledge whose evidence files changed is re-verified (see [learning](learning.md)).

### Incremental indexing

`IncrementalIndex` jobs only process what changed:

- **Git repositories:** the diff between `last_indexed_commit` and the new `HEAD`
  (added, modified, deleted, renamed files).
- **Plain local folders:** current file content hashes are compared with the stored
  `source_files.content_hash` values.

Symbols, embeddings and graph edges of changed files are replaced; deleted files are removed. Because
every edge records `produced_by_repository_id`, a repository's contribution to the graph can be replaced
atomically without touching edges produced by other repositories.

Synchronization is triggered manually (dashboard or REST), on a schedule (`AutoSync`,
`SyncIntervalMinutes` in the indexing policy), or by webhooks (GitHub, Azure DevOps, generic).

## Graph keys and cross-repository resolution

Cross-repository relationships are not configured by hand. They emerge because analyzers in different
repositories, written in different languages, produce graph facts that point at **the same canonical node
key**. `GraphKeys` defines the normalization:

| Node kind | Key format | Normalization |
| --- | --- | --- |
| Repository | `repo:{id}` | - |
| Service | `service:{name}` | trimmed, lower-case |
| Endpoint | `endpoint:{METHOD} {route}` | method upper-cased (`ANY` if unknown); scheme/host and query string stripped; every template parameter (`{id}`, `{id:int}`, `:id`, `<id>`, `${id}`, `[id]`) becomes `{}`; lower-cased; trailing and duplicate slashes removed |
| Table / stored procedure | `table:{name}` / `sproc:{name}` | quotes and brackets removed; default schemas `dbo.` and `public.` dropped; lower-cased |
| Topic (event / queue) | `topic:{name}` | trimmed, lower-case |
| External service | `external:{host or name}` | trimmed, lower-case |
| Package | `package:{ecosystem}:{name}` | lower-case |
| Database / infrastructure / contract | `db:`, `infra:`, `contract:` | as above |

Examples:

| Source | Fact | Key |
| --- | --- | --- |
| C# `[HttpGet("{id:int}")]` on `[Route("api/Orders")]` | exposes | `endpoint:GET /api/orders/{}` |
| TypeScript ``fetch(`/api/orders/${orderId}`)`` | calls | `endpoint:GET /api/orders/{}` |
| Python `client.get(f"/api/orders/{order_id}/status")` (httpx) | calls | `endpoint:GET /api/orders/{}/status` |
| C# `app.MapGet("/api/orders/{id}/status", ...)` | exposes | `endpoint:GET /api/orders/{}/status` |
| SQL `SELECT ... FROM dbo.[Orders]` | reads | `table:orders` |
| EF Core `ToTable("orders")` | reads/writes | `table:orders` |
| `PublishAsync("order-created", ...)` | publishes | `topic:order-created` |
| `HttpClient` to `https://api.stripe.com/v1/payment_intents` | calls | `external:api.stripe.com` |

When the edge `storefront-web --Calls--> endpoint:GET /api/orders/{}` and the edge
`orders-api --Exposes--> endpoint:GET /api/orders/{}` meet at the same node, the platform derives a
repository-level relationship *storefront-web consumes orders-api* with the evidence of both sides. The
bundled [demo ecosystem](../examples/README.md) is built to exercise exactly this:

```mermaid
flowchart LR
    SF[storefront-web] -- "Calls" --> E1["endpoint:GET /api/orders/{}"]
    OA[orders-api] -- "Exposes" --> E1
    SF -- "Calls" --> E2["endpoint:GET /api/catalog/products"]
    CS[catalog-service] -- "Exposes" --> E2
    CS -- "Calls" --> E3["endpoint:GET /api/orders/{}/status"]
    OA -- "Exposes" --> E3
    OA -- "Publishes" --> T["topic:order-created"]
    BW[billing-worker] -- "Subscribes" --> T
    OA -- "Calls" --> X["external:api.stripe.com"]
    OA -- "Writes" --> TB1["table:orders"]
    CS -- "Reads" --> TB2["table:products"]
    BW -- "Writes" --> TB3["table:invoices"]
```

Graph edges carry a confidence: a literal route in an attribute is near-certain, while a route assembled
from string concatenation is less so. The graph powers the dashboard visualization, `get_repository_relationships`,
`get_dependencies` and `analyze_change_impact` (a bounded breadth-first traversal from a node, file or
symbol to everything that depends on it, across repositories).

## Retrieval and ranking

`IRetrievalService` performs **hybrid retrieval** over code symbols and knowledge entries. Each channel
contributes candidates and a score; the scores are fused and then adjusted by trust and learned signals.

| Channel | Mechanism | Good at |
| --- | --- | --- |
| Semantic | pgvector cosine similarity, restricted to vectors of the active embedding model and dimension | paraphrases, conceptual queries (depends on model quality) |
| Full-text | Postgres full-text search over the generated `tsvector` columns | natural-language words in code, docs and knowledge |
| Identifier | exact and trigram (`pg_trgm`) matching on symbol names and fully qualified names; identifier splitting (`OrderCreatedEvent` matches "order created event") | class/method/route names |
| Graph | proximity to nodes matching the query (for example, the repositories exposing or calling a matched endpoint) | "what else is involved" |

Adjustments applied after fusion:

- **Status:** `Active` entries rank normally, `NeedsReview` entries are kept but marked, `Proposed`
  entries are only included on request, and `Outdated`, `Rejected`, `Superseded` and `Merged` entries are
  excluded by default.
- **Trust:** origin (`HumanAuthored` and `Extracted` above `AgentContributed` and `AiInferred`),
  verification status (`Verified` boosted, `Disputed` penalized) and confidence.
- **Learned boost:** each knowledge entry has a `rank_boost` multiplier (1.0 is neutral) recomputed during
  consolidation from helpful / not-helpful feedback and retrieval usage. See [learning](learning.md).
- **Access control:** every query is scoped to the actor's workspace and repository allow-list before
  scoring, never after.

Each hit is returned with the reasons it matched, so agents and the dashboard Playground can explain
results.

### Task context assembly

`get_task_context` is the main entry point for agents. Given a task description (and optional repository
and file hints), `ITaskContextService`:

1. runs hybrid retrieval over knowledge and code;
2. infers **affected repositories** from the hits and from graph relationships between them;
3. collects applicable conventions, decisions, known issues and previous solutions for those repositories;
4. adds the relevant API contracts and cross-repository relationships;
5. packs the result into compact markdown under a **token budget** (the workspace
   `DefaultContextTokenBudget`, 6000 tokens by default, or the caller's `maxTokens`), preferring high-trust,
   high-score items and summarizing or truncating the rest.

Every item carries its knowledge id and provenance (`repo/file:line@sha`), origin and verification markers.
Repository-derived text is fenced and labelled as untrusted data. When retrieval finds nothing good, the
query is recorded as a **knowledge gap**.

## Job queue

Background work runs through a durable queue stored in the `jobs` table (see
[ADR 0004](decisions/0004-postgres-job-queue.md)).

| Kind | Purpose |
| --- | --- |
| `FullIndex` | Sync and analyze an entire repository |
| `IncrementalIndex` | Process only the changes since the last indexed commit |
| `EmbedBackfill` | Embed symbols and knowledge that have no vector for the active model |
| `Consolidate` | Deduplicate, detect conflicts and outdated knowledge, update rank boosts, detect gaps, apply retention |
| `Reevaluate` | Re-verify knowledge whose evidence changed |
| `Summarize` | Optional LLM summaries for a repository |

- **Idempotency.** Each job has an idempotency key (`index:{repositoryId}`, `consolidate:{workspaceId}`,
  ...). A partial unique index on `idempotency_key` where status is `Queued` or `Running` guarantees that
  the same work is never queued twice; enqueueing a duplicate returns the existing job.
- **Claiming.** Runners claim due jobs (`run_after <= now()`) with `SELECT ... FOR UPDATE SKIP LOCKED`,
  set a lease (`locked_by`, `locked_until`) and report progress.
- **Retries.** Failed jobs are retried up to `max_attempts` (3 by default) with a delay; jobs whose lease
  expires (a crashed worker) become claimable again. Handlers are idempotent, so re-running is safe.
- **Dispatch.** Each `IJobHandler` declares the `JobKind` it handles; the runner resolves all handlers
  from dependency injection and dispatches by kind.
- **Scheduling.** Schedulers enqueue periodic syncs (per repository policy) and consolidation (per
  workspace `ConsolidationIntervalMinutes`).

Jobs, their progress and their statistics are visible in the dashboard and through `GET /api/workspaces/{ws}/jobs`.

## Real-time events

Services call `IEventPublisher.PublishAsync(workspaceId, type, payload)` after state changes. Event types
(`ColonyEvents`):

| Type | Raised when |
| --- | --- |
| `job.updated` | A job is queued, progresses, succeeds, fails or is cancelled |
| `repository.updated` | Repository status or profile changes |
| `knowledge.changed` | Knowledge is created, edited, reviewed, merged or marked outdated |
| `conflict.changed` | A conflict is reported or resolved |
| `agent.activity` | An agent invokes an MCP tool |
| `stats.changed` | Overview statistics should be refreshed |

Events are published through Postgres `NOTIFY`, so an event raised in a worker process (or the stdio MCP
process) reaches the API process, which `LISTEN`s and forwards it to dashboard clients through the SignalR
hub `/hubs/events`. Clients call `JoinWorkspace(workspaceId)` and receive `event` messages shaped as
`{ type, workspaceId, payload, at }`, only for workspaces they belong to.

## MCP server

Both MCP transports expose the same tools, defined once in `ContextColony.Mcp`:

- **Streamable HTTP** at `/mcp` in the API host, authenticated with `Authorization: Bearer <agent api key>`.
  Suited to shared team servers.
- **stdio** through the `contextcolony-mcp` binary (`/app/mcp/contextcolony-mcp` in the image), authenticated
  with the `CONTEXTCOLONY_API_KEY` environment variable and connecting directly to the database. Suited to
  local installations (`docker exec -i contextcolony contextcolony-mcp`).

An agent key identifies an `Agent` that belongs to exactly one workspace. Each request builds an
`ActorContext` from the agent: its workspace, its scopes (`Read`, `Contribute`, `Review`) and its optional
repository allow-list. The same `ActorContext` is passed explicitly into every knowledge service, so REST,
MCP over HTTP, MCP over stdio and background jobs all enforce identical rules. Every tool call is recorded
in `tool_invocations` (tool, truncated arguments, result count, estimated tokens, duration), which powers
agent activity views and retrieval-effectiveness statistics.

Tools:

| Group | Tools | Scope |
| --- | --- | --- |
| Orientation | `get_system_overview`, `get_repository_context`, `get_repository_relationships`, `get_dependencies` | Read |
| Search | `search_code`, `search_knowledge`, `get_task_context` | Read |
| Contracts and impact | `get_api_contract`, `analyze_change_impact` | Read |
| Curated knowledge | `get_business_workflow`, `get_architecture_decisions`, `get_coding_standards`, `get_known_issues`, `get_related_solutions` | Read |
| Learning | `propose_knowledge_update`, `submit_task_learning`, `submit_knowledge_feedback`, `report_knowledge_conflict` | Contribute |

Detailed tool documentation lives in [`docs/mcp/`](mcp/), and the REST API in [`docs/api/`](api/). Agent
setup is covered in [`integrations/README.md`](../integrations/README.md).

## Extensibility points

| Extension | Implement | Notes |
| --- | --- | --- |
| Language analyzer | `ILanguageAnalyzer` (`Name`, `CanAnalyze`, `Analyze`) | Must be pure: no I/O, no process execution. Emit symbols, graph facts using `GraphKeys`, and profile hints. |
| Git provider | `IGitService` | Sync, list files, diff and commit history. Must never run repository hooks or code. |
| Embedding provider | `IEmbeddingProvider` | `Name` matches `AiProviderConfig.Provider`; declare `IsLocal` honestly, it drives the privacy policy. |
| Chat provider | `IChatProvider` | Used for summarization, extraction and reranking. |
| Retrieval strategy | `IRetrievalService`, `ITaskContextService` | Add channels or re-ranking while keeping actor scoping. |
| Background work | `IJobHandler` | One handler per `JobKind`; must be idempotent. |
| MCP tools | `ContextColony.Mcp` tool classes | Shared automatically by HTTP and stdio transports. |
| Agent integrations | `integrations/` | Templates, configuration examples and hooks for MCP clients. |

See [CONTRIBUTING.md](../CONTRIBUTING.md) for the development workflow.
