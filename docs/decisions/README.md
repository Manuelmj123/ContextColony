# Architecture decision records

Significant design decisions are recorded here as short ADRs (Status, Context, Decision, Consequences,
Alternatives considered). To propose a change to a decision, open a pull request that adds a new ADR which
supersedes the old one; do not rewrite accepted ADRs.

| # | Decision | Status |
| --- | --- | --- |
| [0001](0001-postgres-for-everything.md) | PostgreSQL (with pgvector and pg_trgm) for metadata, search, vectors, graph, queue and events | Accepted |
| [0002](0002-git-cli-over-libgit2.md) | Use the git CLI instead of libgit2 bindings | Accepted |
| [0003](0003-builtin-local-embeddings-default.md) | Built-in local embedding model as the default | Accepted |
| [0004](0004-postgres-job-queue.md) | Durable job queue in PostgreSQL with `SKIP LOCKED` | Accepted |
| [0005](0005-heuristic-parsers-plus-roslyn.md) | Roslyn for C#, heuristic analyzers for other languages; tree-sitter as a future extension | Accepted |
| [0006](0006-knowledge-trust-model.md) | Knowledge trust model: origin, verification, status and review policies | Accepted |

Template:

```markdown
# NNNN. Title

- Status: Proposed | Accepted | Superseded by NNNN
- Date: YYYY-MM-DD

## Context
## Decision
## Consequences
## Alternatives considered
```
