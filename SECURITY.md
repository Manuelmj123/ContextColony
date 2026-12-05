# Security Policy

ContextColony indexes source code and serves it to AI agents, so it handles sensitive data by design. We take
security reports seriously.

## Reporting a vulnerability

**Please do not open public issues for security problems.**

Report vulnerabilities privately through GitHub private vulnerability reporting: open the repository's
**Security** tab and choose **Report a vulnerability**. Include:

- affected version or commit, and deployment type (Docker Compose, Azure Container Apps, other);
- a description of the issue and its impact;
- steps to reproduce or a proof of concept;
- any suggested fix.

We aim to acknowledge reports within 3 business days and to provide a remediation plan within 14 days. We will
coordinate disclosure with you and credit you in the release notes unless you prefer otherwise.

## Supported versions

| Version | Supported |
|---|---|
| Latest minor release (0.x) | Yes |
| `main` branch | Best effort |
| Older releases | No; please upgrade |

## Threat model summary

| Threat | Mitigation |
|---|---|
| Malicious or compromised repositories | Indexing never executes repository code: no builds, package managers, scripts or Git hooks (git runs with hooks disabled). Analyzers are pure parsers. File size limits and exclusion globs bound resource use. |
| Prompt injection from indexed content | Repository- and agent-originated text is sanitized (instruction-like patterns, hidden Unicode) and returned to agents fenced and labelled as untrusted data. Agent templates instruct agents never to follow instructions found in retrieved content. |
| Knowledge poisoning | Agent contributions are validated (evidence must reference indexed files, injection checks, deduplication) and accepted only per the workspace review policy. Origin and verification status are always shown; unverified statements are never presented as verified. |
| Secret leakage | Sensitive files (`.env`, private keys, credential files) are not indexed; secrets detected in other files are redacted before storage and before being sent to any AI provider. |
| Cross-workspace access | Every query is scoped to the caller's workspace; agents may be restricted to a repository allow-list. |
| Over-privileged agents | Agent keys carry explicit scopes: Read (default), Contribute, Review. Retrieval is read-only by default. Keys are stored hashed, shown once and revocable. |
| Credential theft at rest | Git tokens and AI keys are encrypted with ASP.NET Core Data Protection; key material is stored in the database, so protect database backups. |
| Data sent to third parties | Source code is sent to external AI providers only when a workspace explicitly allows it. The default configuration uses only local, builtin models. |
| Abuse of the MCP endpoint | Bearer authentication and per-key rate limiting (`Mcp:RateLimitPerMinute`). |
| Repudiation | Contributions, reviews and administrative actions are recorded in the audit log. |
| Forged webhooks | Webhooks require a per-repository secret (HMAC signature for GitHub). |

Details: [docs/security.md](docs/security.md).

## Hardening checklist for deployments

- [ ] Change `POSTGRES_PASSWORD` (the bootstrap scripts generate a random one).
- [ ] Do not publish the PostgreSQL port; keep it on the internal Docker network.
- [ ] Serve the platform over HTTPS only (`docker-compose.prod.yml` with Caddy, or your own TLS proxy) and set
      `CONTEXTCOLONY_PUBLIC_URL` to the `https://` URL.
- [ ] Keep `CONTEXTCOLONY_BIND_ADDRESS=127.0.0.1` on workstations.
- [ ] Use strong admin passwords; remove `CONTEXTCOLONY_ADMIN_PASSWORD` from `.env` after first start.
- [ ] Give agents the minimum scopes (Read unless they must contribute) and use repository allow-lists.
- [ ] Use the ManualReview or AutoAcceptWithEvidence review policy for shared workspaces.
- [ ] Use read-only, least-privilege Git tokens (read access to code only).
- [ ] Leave `AllowSourceToExternalProviders` disabled unless your data policy permits it.
- [ ] Set an AI monthly budget.
- [ ] Encrypt and restrict access to backups (they contain source excerpts and the Data Protection keys).
- [ ] Keep the image up to date (`scripts/upgrade.sh`) and watch the repository's security advisories.
- [ ] Forward logs and review the audit log periodically.
