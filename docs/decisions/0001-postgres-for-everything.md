# 0001. PostgreSQL for everything

- Status: Accepted
- Date: 2026-12-05

## Context

ContextColony needs relational metadata (workspaces, repositories, users, agents), full-text search,
fuzzy identifier search, vector similarity search, a knowledge graph with cross-repository traversal, a
durable job queue, cross-process event notification and secure key storage. A typical design would combine
a relational database with a vector database, a search engine, a graph database and a message broker.

The product must be trivial to self-host (clone, configure, `docker compose up`), run on a laptop, and be
deployable to a single VPS or a managed container platform without specialized infrastructure.

## Decision

Use a single PostgreSQL (17) database with the `vector` (pgvector) and `pg_trgm` extensions for all state:

- relational data through EF Core with snake_case naming;
- full-text search with generated `tsvector` columns and GIN indexes;
- fuzzy identifier search with trigram indexes;
- vector search with pgvector, storing an untyped-dimension `vector` plus an `embedding_model` column;
- the knowledge graph as `graph_nodes` / `graph_edges` tables traversed with indexed joins and recursive
  queries (bounded depth);
- the job queue as a table claimed with `FOR UPDATE SKIP LOCKED` ([0004](0004-postgres-job-queue.md));
- cross-process events through `LISTEN` / `NOTIFY`;
- the ASP.NET Data Protection key ring.

## Consequences

- One stateful service to deploy, back up (`pg_dump`), monitor and secure. Managed PostgreSQL offerings
  (for example Azure Database for PostgreSQL Flexible Server) support the required extensions.
- Transactions span metadata, vectors and graph edges, so re-indexing a repository is consistent.
- Hybrid retrieval (vector + full-text + trigram + graph) can be expressed in SQL close to the data.
- Graph traversals are limited in depth and size; very large graphs (millions of edges per workspace)
  would need tuning or a specialized store later.
- Vector search scales well to the expected size (hundreds of thousands to low millions of symbols per
  installation); beyond that, approximate indexes and partitioning become important.

## Alternatives considered

- **Dedicated vector database (Qdrant, Weaviate, ...):** better at very large scale, but another service to
  run and keep consistent with relational data.
- **Graph database (Neo4j, ...):** richer traversal language, but the needed queries (neighbors, bounded
  impact paths, cross-repository joins on shared keys) are simple; not worth a second database.
- **Search engine (Elasticsearch, OpenSearch):** stronger text analysis, heavy to operate.
- **Message broker (RabbitMQ, Redis) for jobs and events:** see [0004](0004-postgres-job-queue.md).
