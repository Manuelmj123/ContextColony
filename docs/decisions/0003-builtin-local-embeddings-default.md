# 0003. Built-in local embeddings as the default

- Status: Accepted
- Date: 2026-12-05

## Context

Semantic search needs embeddings. Most platforms default to a hosted embedding API, which requires an
account, costs money, and sends source code to a third party. A local neural model (ONNX, Ollama) avoids
that but needs a model download, more memory and CPU time, and adds platform-specific native dependencies.

ContextColony must work fully offline, with zero paid services, immediately after `docker compose up`, and
must not send private source code anywhere without explicit configuration.

## Decision

Ship a built-in embedding provider, `builtin` with model id `builtin-hash-v1` (384 dimensions), as the
default. It is a deterministic feature-hashing embedding over identifier-aware tokens (camelCase,
snake_case and kebab-case splitting), word n-grams and character n-grams, normalized for cosine
similarity. It runs in-process, needs no download and produces identical vectors on every machine.

Better models are opt-in through the provider abstraction (`IEmbeddingProvider`): Ollama for fully local
neural embeddings, or OpenAI, Azure OpenAI, Gemini and OpenAI-compatible endpoints.

Every vector is stored with its `embedding_model`, and similarity search only compares vectors of the same
model and dimension, so switching models is safe.

## Consequences

- Zero-configuration, zero-cost, offline semantic-ish search that is strong on identifiers and lexical
  similarity, which is what code search needs most.
- It is not a semantic model: synonyms and concepts ("invoice" vs "bill") are not understood. Hybrid
  retrieval (full-text, trigram identifiers, graph proximity, learned boosts) compensates, and users can
  switch to a neural model at any time.
- Changing the model requires re-embedding (`EmbedBackfill` or reindex); old vectors are ignored, never
  mixed.

## Alternatives considered

- **Hosted embedding API as default:** best quality, but violates the offline / no-paid-API / privacy
  requirements.
- **Bundled ONNX sentence-transformer model:** good quality offline, but adds a large download, native ONNX
  runtime binaries per platform, and significant CPU cost during indexing. Can be added later as another
  provider.
- **Ollama as default:** excellent local option, offered as a compose profile, but too heavy to require
  for a first run.
