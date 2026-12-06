# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

Release notes for a tagged version are taken from the matching section of this file by the release workflow,
so keep the `## [x.y.z]` headings intact.

## [Unreleased]

### Added

Initial feature set planned for **0.1.0**:

- Workspaces that group repositories into one software ecosystem, with role-based membership
  (Viewer, Contributor, Maintainer, Admin) and an audit log.
- Repository registration for local directories, GitHub, Azure DevOps and generic Git remotes; configurable
  branches, include/exclude globs, size limits, automatic sync intervals, webhooks (GitHub, Azure DevOps, generic)
  and incremental indexing based on Git changes (or content hashes for plain local folders).
- Structural indexing: Roslyn-based analysis for C#, heuristic analyzers for TypeScript/JavaScript, Python, Go,
  SQL, configuration and documentation; symbols, endpoints, HTTP consumers, database tables, events/topics,
  external integrations and packages.
- Cross-repository knowledge graph in PostgreSQL with normalized keys (endpoints, tables, topics, packages,
  external services) so facts discovered in different repositories meet at the same node.
- Hybrid retrieval: pgvector similarity, full-text search, trigram/exact identifier matching, graph proximity and
  feedback-driven rank boosts.
- Persistent engineering memory with provenance (repository, file, commit, confidence, origin, verification status,
  evidence) and the learning lifecycle Discover, Extract, Validate, Store, Retrieve, Feedback, Consolidate,
  Reevaluate; configurable review policies; conflict and gap tracking; revision history.
- MCP server (official C# SDK) over Streamable HTTP (`/mcp`) and stdio (`contextcolony-mcp`) with 18 tools,
  including `get_task_context`, `analyze_change_impact`, `submit_task_learning` and `report_knowledge_conflict`;
  agent API keys with Read / Contribute / Review scopes and repository allow-lists; rate limiting.
- Pluggable AI providers per operation (embedding, summarization, extraction, rerank): builtin local embeddings
  (default, offline), Ollama, OpenAI, Azure OpenAI, Anthropic, Gemini and OpenAI-compatible endpoints, with
  caching, batching, concurrency limits, token/cost tracking and a monthly budget.
- React + TypeScript dashboard: overview, repositories, architecture graph, knowledge explorer, learning center,
  agents, playground and settings, with real-time updates over SignalR and dark/light themes.
- Secret detection and redaction during indexing; prompt-injection-aware sanitization of repository-derived content.
- Docker image (API, worker and stdio MCP in one image), Docker Compose for local use and self-hosting, production
  override with Caddy (automatic HTTPS), Azure Container Apps Bicep template, VPS guide, nginx example.
- Bootstrap, backup, restore, upgrade and smoke-test scripts.
- Integration templates for Claude Code (`CLAUDE.md`, MCP setup, lifecycle hooks) and Codex CLI (`AGENTS.md`,
  `config.toml`).
- Demo polyglot ecosystem in `examples/`.
- CI (build, test, dashboard lint/typecheck/build, Docker build), CodeQL, Dependabot and multi-arch image releases to GHCR.

[Unreleased]: https://github.com/Manuelmj123/ContextColony/commits/main
