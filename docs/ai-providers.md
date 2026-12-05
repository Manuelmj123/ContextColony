# AI providers

ContextColony works **without any AI provider**. Out of the box it uses a built-in, deterministic local
embedding model and no LLM; every feature has a deterministic path. AI providers are optional upgrades:
better semantic search, repository and file summaries, and richer knowledge extraction.

- [Operations](#operations)
- [Provider configuration](#provider-configuration)
- [Configuring through environment variables](#configuring-through-environment-variables)
- [Provider examples](#provider-examples)
- [Fully local setup with Ollama](#fully-local-setup-with-ollama)
- [Changing the embedding model](#changing-the-embedding-model)
- [Privacy rules](#privacy-rules)
- [Budgets, caching, batching and retries](#budgets-caching-batching-and-retries)
- [Usage tracking and testing](#usage-tracking-and-testing)

## Operations

Each operation is configured independently, so you can, for example, keep embeddings local and use a
hosted model only for summaries.

| Operation | Used for | Default | If disabled or unavailable |
| --- | --- | --- | --- |
| `Embedding` | Vectors for code symbols and knowledge (semantic search) | `builtin` / `builtin-hash-v1`, 384 dimensions | (always available: builtin) |
| `Summarization` | Repository and symbol summaries | `none` | Deterministic summaries from code structure, README and profile |
| `Extraction` | LLM-assisted knowledge extraction from code and commits | `none` | Deterministic extraction only |
| `Rerank` | Optional re-ordering of retrieval results | `none` | Hybrid ranking without a reranker |

LLM calls are optional everywhere: when no provider is configured, the privacy policy forbids it, or the
budget is exhausted, the platform falls back to deterministic behavior. It also avoids LLM calls when
deterministic analysis or existing knowledge is sufficient.

## Provider configuration

Provider ids: `builtin`, `ollama`, `openai`, `azure-openai`, `anthropic`, `gemini`, `openai-compatible`,
`none`.

| Provider | Embeddings | Chat (summaries, extraction, rerank) | Local |
| --- | --- | --- | --- |
| `builtin` | Yes (feature hashing, `builtin-hash-v1`) | No | Yes |
| `ollama` | Yes | Yes | Yes when the endpoint is on your machine or network |
| `openai` | Yes | Yes | No |
| `azure-openai` | Yes | Yes | No |
| `anthropic` | No | Yes | No |
| `gemini` | Yes | Yes | No |
| `openai-compatible` | Yes | Yes | Yes when the endpoint is local (LM Studio, vLLM, llama.cpp server, ...) |
| `none` | - | Disables the operation | - |

Each operation has these settings (`AiProviderConfig`):

| Field | Description |
| --- | --- |
| `Provider` | One of the provider ids above |
| `Model` | Model name (Azure OpenAI: the deployment name) |
| `Endpoint` | Base URL, required for `ollama`, `azure-openai` and `openai-compatible`; optional override for others |
| `CredentialId` | Id of an API key stored encrypted in the database (Settings -> Credentials) |
| `ApiKeyEnvVar` | Alternatively, the name of an environment variable holding the key (for example `OPENAI_API_KEY`) |
| `Dimensions` | Embedding dimensions (embeddings only) |
| `ApiVersion` | Azure OpenAI API version |
| `InputCostPerMillion`, `OutputCostPerMillion` | USD per million tokens, used for cost estimation and budgets |

Global settings: `MonthlyBudgetUsd` (10 by default), `MaxConcurrency` (4), `CacheEnabled` (true),
`EmbeddingBatchSize` (64).

**Where configuration lives.** The AI configuration is stored in the database and edited in the dashboard
under **Settings -> AI providers** (also during onboarding). Environment variables (`Ai:*` configuration
keys) provide the initial defaults; once settings are saved in the dashboard, the saved values take
precedence. API keys are best stored as encrypted credentials in the dashboard; environment variables are
supported for container-native secret management.

## Configuring through environment variables

The bundled `docker-compose.yml` maps `.env` variables to configuration keys:

| `.env` variable | Configuration key |
| --- | --- |
| `AI_EMBEDDING_PROVIDER`, `AI_EMBEDDING_MODEL`, `AI_EMBEDDING_DIMENSIONS`, `AI_EMBEDDING_ENDPOINT`, `AI_EMBEDDING_API_KEY_ENV`, `AI_EMBEDDING_API_VERSION` | `Ai:Embedding:Provider`, `:Model`, `:Dimensions`, `:Endpoint`, `:ApiKeyEnvVar`, `:ApiVersion` |
| `AI_SUMMARIZATION_*` | `Ai:Summarization:*` |
| `AI_EXTRACTION_*` | `Ai:Extraction:*` |
| `AI_RERANK_*` | `Ai:Rerank:*` |
| `AI_MONTHLY_BUDGET_USD` | `Ai:MonthlyBudgetUsd` |
| `AI_MAX_CONCURRENCY` | `Ai:MaxConcurrency` |
| `AI_EMBEDDING_BATCH_SIZE` | `Ai:EmbeddingBatchSize` |
| `AI_CACHE_ENABLED` | `Ai:CacheEnabled` |
| `OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `GEMINI_API_KEY`, `AZURE_OPENAI_API_KEY` | Passed through; referenced by `*_API_KEY_ENV` |

Outside Docker Compose, use the standard ASP.NET Core form with double underscores, for example
`Ai__Embedding__Provider=ollama`. The full list is in [configuration](configuration.md).

## Provider examples

The snippets below use `.env` variables. The same values can be entered in the dashboard.

### OpenAI

```dotenv
OPENAI_API_KEY=<your key>
AI_EMBEDDING_PROVIDER=openai
AI_EMBEDDING_MODEL=text-embedding-3-small
AI_EMBEDDING_DIMENSIONS=1536
AI_EMBEDDING_API_KEY_ENV=OPENAI_API_KEY
AI_SUMMARIZATION_PROVIDER=openai
AI_SUMMARIZATION_MODEL=gpt-4o-mini
AI_SUMMARIZATION_API_KEY_ENV=OPENAI_API_KEY
```

Model names change over time; use any embedding or chat model your account offers.

### Azure OpenAI

```dotenv
AZURE_OPENAI_API_KEY=<your key>
AI_EMBEDDING_PROVIDER=azure-openai
AI_EMBEDDING_ENDPOINT=https://<resource-name>.openai.azure.com
AI_EMBEDDING_MODEL=<embedding deployment name>
AI_EMBEDDING_DIMENSIONS=1536
AI_EMBEDDING_API_VERSION=<api version, e.g. one listed in the Azure OpenAI docs>
AI_EMBEDDING_API_KEY_ENV=AZURE_OPENAI_API_KEY
AI_SUMMARIZATION_PROVIDER=azure-openai
AI_SUMMARIZATION_ENDPOINT=https://<resource-name>.openai.azure.com
AI_SUMMARIZATION_MODEL=<chat deployment name>
AI_SUMMARIZATION_API_VERSION=<api version>
AI_SUMMARIZATION_API_KEY_ENV=AZURE_OPENAI_API_KEY
```

With Azure OpenAI, `Model` is the **deployment name**, not the underlying model name.

### Anthropic

Anthropic models are used for summarization, extraction and reranking. Anthropic does not offer an
embeddings API, so combine it with another embedding provider (for example `builtin` or `ollama`).

```dotenv
ANTHROPIC_API_KEY=<your key>
AI_SUMMARIZATION_PROVIDER=anthropic
AI_SUMMARIZATION_MODEL=<a current Claude model id>
AI_SUMMARIZATION_API_KEY_ENV=ANTHROPIC_API_KEY
AI_EXTRACTION_PROVIDER=anthropic
AI_EXTRACTION_MODEL=<a current Claude model id>
AI_EXTRACTION_API_KEY_ENV=ANTHROPIC_API_KEY
```

### Google Gemini

```dotenv
GEMINI_API_KEY=<your key>
AI_EMBEDDING_PROVIDER=gemini
AI_EMBEDDING_MODEL=<a Gemini embedding model>
AI_EMBEDDING_DIMENSIONS=<its output dimensions>
AI_EMBEDDING_API_KEY_ENV=GEMINI_API_KEY
AI_SUMMARIZATION_PROVIDER=gemini
AI_SUMMARIZATION_MODEL=<a Gemini chat model>
AI_SUMMARIZATION_API_KEY_ENV=GEMINI_API_KEY
```

### OpenAI-compatible endpoints

Any server implementing the OpenAI `embeddings` and `chat/completions` APIs works: LM Studio, vLLM,
llama.cpp server, LocalAI, or a hosted gateway.

```dotenv
# LM Studio running on the Docker host
AI_EMBEDDING_PROVIDER=openai-compatible
AI_EMBEDDING_ENDPOINT=http://host.docker.internal:1234/v1
AI_EMBEDDING_MODEL=<loaded embedding model>
AI_EMBEDDING_DIMENSIONS=<its output dimensions>
AI_SUMMARIZATION_PROVIDER=openai-compatible
AI_SUMMARIZATION_ENDPOINT=http://host.docker.internal:1234/v1
AI_SUMMARIZATION_MODEL=<loaded chat model>
```

An `openai-compatible` endpoint on a local or private address is treated as local for the privacy policy;
a public endpoint is treated as external. `host.docker.internal` resolves to the host on Docker Desktop
(Windows, macOS); on Linux add `extra_hosts: ["host.docker.internal:host-gateway"]` to the service.

## Fully local setup with Ollama

No API subscription, nothing leaves your machine.

1. Start the stack with the `ollama` profile. The one-shot `ollama-pull` service downloads the models set
   in `OLLAMA_EMBED_MODEL` (default `nomic-embed-text`) and `OLLAMA_CHAT_MODEL` (default `qwen2.5:3b`;
   `llama3.2:3b` is a good alternative):

   ```bash
   docker compose --profile ollama up -d
   docker compose logs -f ollama-pull     # wait for "Ollama models ready."
   ```

2. Point the operations at Ollama in `.env`:

   ```dotenv
   AI_EMBEDDING_PROVIDER=ollama
   AI_EMBEDDING_MODEL=nomic-embed-text
   AI_EMBEDDING_DIMENSIONS=768
   AI_EMBEDDING_ENDPOINT=http://ollama:11434
   AI_SUMMARIZATION_PROVIDER=ollama
   AI_SUMMARIZATION_MODEL=qwen2.5:3b
   AI_SUMMARIZATION_ENDPOINT=http://ollama:11434
   AI_EXTRACTION_PROVIDER=ollama
   AI_EXTRACTION_MODEL=qwen2.5:3b
   AI_EXTRACTION_ENDPOINT=http://ollama:11434
   ```

3. Apply: `docker compose --profile ollama up -d` (recreates the app container with the new environment),
   or enter the same values in Settings -> AI providers and use **Test** to check connectivity.

4. Re-embed existing content for the new model (see below).

Small chat models (3B parameters) run on a CPU but are slow for large repositories; enable GPU support in
the compose file if available, or keep `Summarization` disabled and use Ollama only for embeddings. Ollama
already running on the host can be used instead of the container with
`http://host.docker.internal:11434`.

## Changing the embedding model

Every stored vector is tagged with the model that produced it (`embedding_model`), and similarity search
only compares vectors of the active model and dimension. Changing the embedding model is therefore safe,
but semantic search only covers content embedded with the new model. To re-embed:

- trigger a **reindex** of each repository (dashboard or `POST .../repositories/{id}/reindex`), and/or
- let the `EmbedBackfill` job fill in vectors that are missing for the active model.

Full-text and identifier search keep working during the transition.

## Privacy rules

- **Source code never goes to an external provider by default.** Each provider reports whether a
  configuration is local (`builtin`, `ollama` and `openai-compatible` on local or private endpoints). When a
  request contains source code, a non-local provider is used only if the workspace setting
  **Allow source code to external providers** (`AllowSourceToExternalProviders`) is enabled.
- **Fallback, not failure.** If the policy forbids an external provider, embeddings fall back to the
  built-in model and chat operations are skipped (deterministic behavior), so nothing leaves the machine.
- **Disclosure.** Provider choices and the per-workspace source-code setting are explicit, visible settings
  (Settings -> AI providers and workspace settings); nothing is sent externally by default.
- **Keys.** API keys are stored encrypted (ASP.NET Data Protection) or read from environment variables;
  they are never returned by the API in plain text (only a short hint).

## Budgets, caching, batching and retries

- **Budget.** `MonthlyBudgetUsd` caps estimated spending per calendar month across paid providers, based on
  token counts and the configured `InputCostPerMillion` / `OutputCostPerMillion`. When the budget is reached,
  embeddings fall back to the built-in model and LLM operations are skipped until the next month (or until
  the budget is raised).
- **Caching.** When `CacheEnabled` is true, embeddings and completions are cached in the `ai_cache` table,
  keyed by a hash of provider, model, dimensions and input. Re-indexing unchanged code costs nothing.
- **Batching.** Embedding requests are sent in batches of `EmbeddingBatchSize`.
- **Concurrency.** At most `MaxConcurrency` provider requests run at once per process.
- **Retries and timeouts.** Provider HTTP calls use resilience policies (retries with backoff for
  transient failures, per-attempt and total timeouts).

## Usage tracking and testing

- Token usage and estimated cost are recorded per operation, provider and model (`ai_usage`), including
  cache hits. The dashboard shows month-to-date cost against the budget; the same data is available from
  `GET /api/settings/ai/usage?days=30`.
- `POST /api/settings/ai/test` (the **Test** button in Settings and onboarding) checks a provider
  configuration before saving it, for example by embedding a sample text and reporting the returned
  dimension.

See also: [configuration](configuration.md), [security](security.md), [troubleshooting](troubleshooting.md).
