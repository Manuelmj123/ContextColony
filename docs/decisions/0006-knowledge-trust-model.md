# 0006. Knowledge trust model

- Status: Accepted
- Date: 2026-12-05

## Context

ContextColony learns from deterministic code analysis, from optional LLMs, from coding agents and from
engineers. Agent and LLM statements can be wrong (hallucinations) or malicious (prompt injection, knowledge
poisoning). If such statements became permanent "facts", every future agent session would be misled.
At the same time, requiring a human to approve everything would stop the platform from learning.

## Decision

Model trust explicitly on every knowledge entry, with three independent dimensions plus confidence:

- **Origin** (immutable): `Extracted` (deterministic analysis), `AiInferred` (LLM), `AgentContributed`
  (MCP contribution tools), `HumanAuthored` (dashboard).
- **Verification:** `Unverified`, `Verified`, `Disputed`.
- **Status:** `Proposed`, `Active`, `NeedsReview`, `Outdated`, `Rejected`, `Superseded`, `Merged`.
- **Confidence** (0..1) and a learned **rank boost** from feedback and usage.

Every entry has evidence (repository, file, lines, commit SHA, file content hash) and an immutable revision
history. Contributions are accepted according to a per-workspace **review policy**: `ManualReview`,
`AutoAcceptWithEvidence` (default: evidence verified against the index and confidence at least
`AutoAcceptMinConfidence`, 0.7 by default) or `AutoAcceptTrusted` (agents with the Review scope).
Contributions require an explicit `Contribute` scope; anything flagged by sanitization is never
auto-accepted. Retrieval weights entries by status, origin, verification, confidence and rank boost, and
always shows these markers to agents.

## Consequences

- Agents can distinguish verified, code-backed facts from unverified inferences and act accordingly.
- Teams choose their own balance between learning speed and control.
- Knowledge whose evidence changes is flagged (`NeedsReview`) or retired (`Outdated`) automatically
  instead of silently going stale.
- More states mean more UI and more rules; the Learning Center review queue and conflict views exist to
  keep this manageable.

## Alternatives considered

- **Treat all knowledge equally:** simple, but makes poisoning and hallucination permanent.
- **Human approval for everything:** safe, but the platform would not learn from agent work at scale.
- **Model fine-tuning on accepted knowledge:** expensive, opaque, provider-specific and impossible to
  correct precisely; persistent memory with provenance is auditable and reversible.
