# Contributing to ContextColony

Thanks for your interest in improving ContextColony. This guide covers the development setup, the project layout,
the most common extension points and the pull request process. By participating you agree to the
[Code of Conduct](CODE_OF_CONDUCT.md).

## Ways to contribute

- Report bugs and request features through GitHub issues (use the templates).
- Improve documentation and examples.
- Add a language analyzer, Git provider, AI provider, retrieval strategy, MCP tool or agent integration.
- Fix issues labelled `good first issue` or `help wanted`.

Security problems must **not** be reported in public issues; see [SECURITY.md](SECURITY.md).

## Development setup

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Node.js 22](https://nodejs.org/) (npm included)
- Docker (for PostgreSQL with pgvector)
- Git

### 1. Start PostgreSQL

The Compose `postgres` service does not publish its port by default. Either uncomment the `ports:` section of the
`postgres` service in `docker-compose.yml` (it binds to `127.0.0.1:${POSTGRES_PORT:-5432}`) and run:

```bash
docker compose up -d postgres
```

or start a standalone development database on a port of your choice:

```bash
docker run -d --name colony-devdb -p 127.0.0.1:55432:5432 \
  -e POSTGRES_USER=colony -e POSTGRES_PASSWORD=colony -e POSTGRES_DB=contextcolony \
  pgvector/pgvector:pg17
```

### 2. Run the API

Point the API at the database with an environment variable (or `dotnet user-secrets`):

```bash
export ConnectionStrings__Colony="Host=localhost;Port=55432;Database=contextcolony;Username=colony;Password=colony"
dotnet run --project src/ContextColony.Api
```

```powershell
$env:ConnectionStrings__Colony = "Host=localhost;Port=55432;Database=contextcolony;Username=colony;Password=colony"
dotnet run --project src/ContextColony.Api
```

The API applies database migrations on startup. By default it also runs the background job runner
(`Workers__Enabled=true`). Remote repositories are cloned to `Storage__RepositoriesPath`; set it to a writable local
folder when running outside Docker.

### 3. Run the dashboard

```bash
cd web
npm install
npm run dev
```

The Vite dev server proxies API calls to the backend; open the URL it prints.

### 4. Run the tests

```bash
dotnet test
```

Integration tests that need PostgreSQL read the connection string from the `COLONY_TEST_DB` environment variable
(use a dedicated test database, never your real data). Tests that need it are skipped when it is not set.

```bash
export COLONY_TEST_DB="Host=localhost;Port=55432;Database=contextcolony_test;Username=colony;Password=colony"
dotnet test
```

Dashboard checks:

```bash
cd web && npm run lint && npm run build
```

### Building the Docker image

```bash
docker build -t contextcolony:local .
docker compose up -d
```

## Project layout

```
src/
  ContextColony.Domain/          entities and enums (no dependencies)
  ContextColony.Application/     interfaces, DTOs, ActorContext, GraphKeys (contracts)
  ContextColony.Infrastructure/  EF Core/Postgres, git, analyzers, AI providers, retrieval, learning, jobs, events
  ContextColony.Mcp/             MCP tool definitions (shared by the HTTP and stdio hosts)
  ContextColony.Api/             REST + SignalR + MCP Streamable HTTP + serves the dashboard
  ContextColony.Worker/          standalone background job runner
  ContextColony.McpStdio/        MCP over stdio (binary: contextcolony-mcp)
web/                             React + TypeScript dashboard (Vite)
tests/                           xUnit tests
examples/                        demo ecosystem used for manual testing and demos
integrations/                    agent templates (CLAUDE.md, AGENTS.md, hooks, MCP configs)
deploy/, scripts/                deployment templates and operational scripts
docs/                            documentation and architecture decision records
```

Dependency direction: Domain <- Application <- Infrastructure <- (Api, Worker, McpStdio). Mcp depends only on
Application. NuGet versions are managed centrally in `Directory.Packages.props`.

## Extension points

### Language analyzer

Implement `ILanguageAnalyzer` (`ContextColony.Application.Indexing`):

```csharp
public sealed class RubyAnalyzer : ILanguageAnalyzer
{
    public string Name => "ruby";
    public bool CanAnalyze(SourceDocument document) => document.Language == "ruby";
    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        // add ExtractedSymbol entries (classes, methods, endpoints...) and GraphFact entries
        // (exposes endpoint, calls endpoint, reads table, publishes topic...) using GraphKeys.
        return result;
    }
}
```

Rules:

- Analyzers must be **pure**: no file or network I/O, no process execution, never evaluate repository code.
- Build graph keys with `GraphKeys` (for example `GraphKeys.Endpoint("GET", "/api/orders/{id}")`) so facts from
  different languages meet at the same node.
- Register the analyzer in the indexing DI registration (`Infrastructure/Indexing`), and teach `ILanguageDetector`
  the file extensions if the language is new.
- Add unit tests with small source snippets, including tricky cases (comments, string templates, generics).

### Git provider

Repository providers are listed in `RepositoryProvider` (Local, GitHub, AzureDevOps, Git) and handled by the
`IGitService` implementation, which uses the git CLI with hooks disabled. A new provider typically needs: a
`RepositoryProvider` value, clone URL/authentication handling in the git service, and (optionally) a webhook
endpoint that verifies the provider's signature and enqueues an incremental index job.

### AI provider

Implement `IEmbeddingProvider` and/or `IChatProvider` (`ContextColony.Application.AI`). `Name` must match the
`Provider` value users put into `AiProviderConfig` (for example `"mistral"`). Return `IsLocal(config) == true` only
if data never leaves the user's infrastructure; the privacy policy relies on it to decide whether source code may be
sent. Report token counts so cost tracking and budgets work. Register the provider in the AI DI registration.
Caching, batching, retries, concurrency and budgets are applied by the surrounding services, not by the provider.

### Retrieval strategy

Retrieval is behind `IRetrievalService` (hybrid: vector, full-text, identifiers, graph proximity, learned boosts).
New signals should be added as additional scored candidates in the hybrid ranking, respecting workspace and
repository filters from `SearchScope`/`ActorContext`. Include before/after relevance examples in the PR.

### MCP tool

Tools live in `src/ContextColony.Mcp` and are shared by the HTTP and stdio hosts. Keep outputs compact markdown,
include knowledge ids and provenance, fence repository-derived text as untrusted data, enforce scopes
(contribution tools require Contribute) and always pass the caller's `ActorContext` to services. Document new tools
in `docs/mcp/`.

### Background job

Implement `IJobHandler` for a `JobKind`. Handlers must be idempotent (safe to re-run after a crash), report progress
through `IJobProgress`, and publish events after state changes.

## Database migrations

Migrations live in `src/ContextColony.Infrastructure/Persistence/Migrations` and are applied automatically at
startup.

```bash
dotnet tool restore
dotnet ef migrations add AddSomething \
  -p src/ContextColony.Infrastructure \
  -s src/ContextColony.Infrastructure \
  -o Persistence/Migrations
```

- Use snake_case naming (the context applies it automatically).
- Review the generated SQL (`dotnet ef migrations script`) for anything destructive.
- Never edit a migration that has been released; add a new one.

## Coding conventions

- C#: nullable reference types enabled, file-scoped namespaces, `async` all the way with `CancellationToken`,
  primary constructors where they help readability. Follow `.editorconfig` if present and the style of the
  surrounding code.
- Every service that reads or writes data must filter by `actor.WorkspaceId` and check
  `actor.CanAccessRepository(...)`.
- Treat all repository content and agent contributions as untrusted. Never execute it, never interpolate it into
  prompts without sanitization.
- JSON: camelCase, enums as strings, ISO-8601 dates.
- No mock data or fake metrics in production code paths.
- TypeScript: strict mode, functional React components, no `any` without a comment explaining why.
- Keep pull requests focused; prefer small, reviewable changes.

## Pull request process

1. Fork the repository and create a branch from `main`.
2. Make your change with tests and documentation.
3. Run `dotnet build`, `dotnet test`, and in `web/` `npm run lint` and `npm run build`.
4. Add an entry under `## [Unreleased]` in [CHANGELOG.md](CHANGELOG.md) for user-visible changes.
5. Open a pull request using the template. Describe the motivation, the change and how you tested it.
6. CI must pass. A maintainer reviews; please respond to feedback and keep the branch up to date.

Commit messages: short imperative subject line (for example `Add Ruby analyzer`), optional body explaining why.

## Releases

Maintainers tag `vX.Y.Z` on `main`. The release workflow builds multi-architecture images, pushes them to
`ghcr.io/manuelmj123/contextcolony` and creates a GitHub release using the matching CHANGELOG section.
