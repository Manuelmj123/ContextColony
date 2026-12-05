# Configuration reference

ContextColony is configured at three levels:

1. **Environment** (`.env`, read by Docker Compose and mapped to ASP.NET Core configuration keys). Covers
   infrastructure, URLs, workers and initial AI defaults.
2. **System settings** (dashboard, **Settings**; administrators). AI providers, credentials, users. Stored in the
   database.
3. **Workspace settings and repository indexing policies** (dashboard). Review policy, context budget, retention,
   privacy, sync schedule, exclusions.

ASP.NET Core maps environment variables to configuration keys by replacing `:` with `__`
(`ConnectionStrings__Colony` is `ConnectionStrings:Colony`). When running the .NET projects directly you can use the
`__` form, `appsettings.json` or `dotnet user-secrets`.

## Environment variables (`.env`)

### Database

| Variable | Default | Maps to | Description |
|---|---|---|---|
| `POSTGRES_USER` | `colony` | `ConnectionStrings__Colony` (Username) | Database user; also initializes the `postgres` container |
| `POSTGRES_PASSWORD` | `colony` | `ConnectionStrings__Colony` (Password) | Database password. Change it; letters and digits only. Applied when the volume is first created |
| `POSTGRES_DB` | `contextcolony` | `ConnectionStrings__Colony` (Database) | Database name |
| `POSTGRES_MAX_POOL_SIZE` | `50` | `ConnectionStrings__Colony` (Maximum Pool Size) | Npgsql pool size per process |
| `POSTGRES_PORT` | `5432` | (host port) | Used only if you uncomment the `postgres` `ports:` section |

Compose builds the connection string
`Host=postgres;Port=5432;Database=...;Username=...;Password=...;Maximum Pool Size=...`. To use an external
PostgreSQL server (version 15+ with the `vector` and `pg_trgm` extensions available), set
`ConnectionStrings__Colony` directly in a compose override.

### Application

| Variable | Default | Maps to | Description |
|---|---|---|---|
| `CONTEXTCOLONY_IMAGE` | `contextcolony:local` | (image) | Image to run. `contextcolony:local` is built from the checkout; use `ghcr.io/OWNER/contextcolony:<version>` for releases (`OWNER` = publishing GitHub user/org) |
| `CONTEXTCOLONY_BIND_ADDRESS` | `127.0.0.1` | (host interface) | `0.0.0.0` exposes the port to your network |
| `CONTEXTCOLONY_PORT` | `8080` | (host port) | Dashboard, REST API and MCP endpoint |
| `CONTEXTCOLONY_PUBLIC_URL` | `http://localhost:8080` | `App__PublicUrl` | Base URL used for links, webhook URLs, MCP URL and agent setup snippets |
| `REPOS_DIR` | `./examples` | (volume `/repos`, read-only) | Host folder with local repositories; register them as `/repos/<folder>` |
| `WORKERS_ENABLED` | `true` | `Workers__Enabled` (API only) | Run the background job runner in the API process. Dedicated workers always run it |
| `MCP_RATE_LIMIT_PER_MINUTE` | `120` | `Mcp__RateLimitPerMinute` | Maximum MCP tool calls per agent key per minute |
| `LOG_LEVEL` | `Information` | `Logging__LogLevel__Default` | `Trace`, `Debug`, `Information`, `Warning`, `Error` |

Fixed in the container (normally not changed): `Storage__RepositoriesPath=/data/repos` (where remote repositories
are cloned, inside the `colony-data` volume), `ASPNETCORE_URLS=http://+:8080`.

### Unattended first-run setup

| Variable | Default | Maps to | Description |
|---|---|---|---|
| `CONTEXTCOLONY_ADMIN_EMAIL` | (empty) | `Auth__BootstrapAdminEmail` | If set together with the password, the first admin is created on start (ignored once any user exists) |
| `CONTEXTCOLONY_ADMIN_PASSWORD` | (empty) | `Auth__BootstrapAdminPassword` | Remove from `.env` after the first start |

### AI providers

These values are the **initial defaults** of the AI settings (`Ai:*`, bound to `AiSettings`). Settings saved later
in the dashboard (**Settings**, **AI providers**) are stored in the database and take precedence.
Provider ids: `builtin`, `ollama`, `openai`, `azure-openai`, `anthropic`, `gemini`, `openai-compatible`, `none`.

| Variable | Default | Maps to | Notes |
|---|---|---|---|
| `AI_EMBEDDING_PROVIDER` | `builtin` | `Ai__Embedding__Provider` |
| `AI_EMBEDDING_MODEL` | `builtin-hash-v1` | `Ai__Embedding__Model` |
| `AI_EMBEDDING_DIMENSIONS` | `384` | `Ai__Embedding__Dimensions` |
| `AI_EMBEDDING_ENDPOINT` | (empty) | `Ai__Embedding__Endpoint` |
| `AI_EMBEDDING_API_KEY_ENV` | (empty) | `Ai__Embedding__ApiKeyEnvVar` |
| `AI_EMBEDDING_API_VERSION` | (empty) | `Ai__Embedding__ApiVersion` |
| `AI_SUMMARIZATION_PROVIDER` | `none` | `Ai__Summarization__Provider` |
| `AI_SUMMARIZATION_MODEL` | (empty) | `Ai__Summarization__Model` |
| `AI_SUMMARIZATION_ENDPOINT` | (empty) | `Ai__Summarization__Endpoint` |
| `AI_SUMMARIZATION_API_KEY_ENV` | (empty) | `Ai__Summarization__ApiKeyEnvVar` |
| `AI_SUMMARIZATION_API_VERSION` | (empty) | `Ai__Summarization__ApiVersion` |
| `AI_EXTRACTION_PROVIDER` | `none` | `Ai__Extraction__Provider` |
| `AI_EXTRACTION_MODEL` | (empty) | `Ai__Extraction__Model` |
| `AI_EXTRACTION_ENDPOINT` | (empty) | `Ai__Extraction__Endpoint` |
| `AI_EXTRACTION_API_KEY_ENV` | (empty) | `Ai__Extraction__ApiKeyEnvVar` |
| `AI_EXTRACTION_API_VERSION` | (empty) | `Ai__Extraction__ApiVersion` |
| `AI_RERANK_PROVIDER` | `none` | `Ai__Rerank__Provider` |
| `AI_RERANK_MODEL` | (empty) | `Ai__Rerank__Model` |
| `AI_RERANK_ENDPOINT` | (empty) | `Ai__Rerank__Endpoint` |
| `AI_RERANK_API_KEY_ENV` | (empty) | `Ai__Rerank__ApiKeyEnvVar` |
| `AI_MONTHLY_BUDGET_USD` | `10` | `Ai__MonthlyBudgetUsd` |
| `AI_MAX_CONCURRENCY` | `4` | `Ai__MaxConcurrency` |
| `AI_EMBEDDING_BATCH_SIZE` | `64` | `Ai__EmbeddingBatchSize` |
| `AI_CACHE_ENABLED` | `true` | `Ai__CacheEnabled` |
| `OPENAI_API_KEY` | (empty) | env passthrough | Referenced via `AI_*_API_KEY_ENV=OPENAI_API_KEY` |
| `ANTHROPIC_API_KEY` | (empty) | env passthrough | |
| `GEMINI_API_KEY` | (empty) | env passthrough | |
| `AZURE_OPENAI_API_KEY` | (empty) | env passthrough | |
| `OLLAMA_EMBED_MODEL` | `nomic-embed-text` | (`ollama-pull` service) | Model pulled by the `ollama` profile |
| `OLLAMA_CHAT_MODEL` | `qwen2.5:3b` | (`ollama-pull` service) | Model pulled by the `ollama` profile |

Per-provider fields (`Endpoint`, `ApiVersion`, cost per million tokens) and complete examples are in
[ai-providers.md](ai-providers.md). Instead of environment variables, API keys can be stored encrypted in the
database (**Settings**, **Credentials**) and referenced by the provider configuration.

### Observability

| Variable | Default | Description |
|---|---|---|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | (empty) | OTLP endpoint for traces and metrics, e.g. `http://otel-collector:4317`. Empty disables export |
| `OTEL_SERVICE_NAME` | `contextcolony` | Set by Compose |

### Production override (`docker-compose.prod.yml`)

| Variable | Default | Description |
|---|---|---|
| `CONTEXTCOLONY_DOMAIN` | (required) | Public DNS name served by Caddy with automatic HTTPS. Also sets `App__PublicUrl=https://<domain>` |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | `true` (set by the override and the Azure template) | Honors `X-Forwarded-For`/`X-Forwarded-Proto` from the reverse proxy |

## Application configuration keys

For running outside Compose (development, custom orchestrators):

| Key | Default | Description |
|---|---|---|
| `ConnectionStrings:Colony` | (required) | Npgsql connection string |
| `Workers:Enabled` | `true` (API) | Host the job runner and schedulers in the API process |
| `Storage:RepositoriesPath` | `/data/repos` | Clone cache for remote repositories |
| `App:PublicUrl` | `http://localhost:8080` | Public base URL |
| `Auth:BootstrapAdminEmail`, `Auth:BootstrapAdminPassword` | (unset) | Unattended first admin |
| `Ai:*` | see above | Initial `AiSettings` |
| `Mcp:RateLimitPerMinute` | `120` (Compose) | MCP rate limit per agent key |

The stdio MCP server (`contextcolony-mcp`) needs `ConnectionStrings__Colony` and `CONTEXTCOLONY_API_KEY`; inside the
`contextcolony` container the connection string is already set.

## Workspace settings (dashboard)

Workspace admins configure these in **Settings**, **Workspace**:

| Setting | Default | Description |
|---|---|---|
| Review policy | `AutoAcceptWithEvidence` | `ManualReview`: every contribution waits for a human. `AutoAcceptWithEvidence`: auto-accept when the evidence references real indexed files. `AutoAcceptTrusted`: auto-accept from agents with the Review scope, others manual |
| Auto-accept minimum confidence | `0.7` | Contributions below this confidence always go to review |
| Default context token budget | `6000` | Default size of `get_task_context` responses |
| Telemetry retention | `90` days | Tool invocation and usage history |
| Rejected knowledge retention | `180` days | How long rejected contributions are kept |
| Allow source code to external providers | `false` | If false, source code is only embedded/summarized with local providers |
| Consolidation interval | `60` minutes | Schedule for deduplication, contradiction detection and rank recomputation |

Members have roles: **Viewer** (read), **Contributor** (propose knowledge), **Maintainer** (review), **Admin**
(manage workspace, members, repositories). Agents have scopes **Read**, **Contribute**, **Review** and an optional
repository allow-list.

## Repository indexing policy (dashboard)

Each repository has its own policy (**Repositories**, repository, **Settings**):

| Setting | Default |
|---|---|
| Include globs | (empty = everything not excluded) |
| Exclude globs | `**/node_modules/**`, `**/bin/**`, `**/obj/**`, `**/dist/**`, `**/build/**`, `**/.git/**`, `**/vendor/**`, `**/*.min.js`, `**/*.lock`, `**/package-lock.json`, `**/.venv/**`, `**/__pycache__/**` |
| Max file size | 512 KB |
| Auto sync | on, every 30 minutes |
| Secret detection | on |
| AI summaries | off (requires a configured and permitted summarization provider) |
