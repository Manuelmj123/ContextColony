# Security

ContextColony stores and serves source code and engineering knowledge, which are usually sensitive, and it
feeds that content to AI agents, which can be manipulated by text they read. This document describes the
threat model and the controls in place. To report a vulnerability, follow [SECURITY.md](../SECURITY.md).

- [Threat model](#threat-model)
- [Untrusted repository content](#untrusted-repository-content)
- [Prompt injection](#prompt-injection)
- [Secret detection and redaction](#secret-detection-and-redaction)
- [Authentication and authorization](#authentication-and-authorization)
- [Agent keys and MCP](#agent-keys-and-mcp)
- [Credential storage](#credential-storage)
- [Webhooks](#webhooks)
- [Audit logging](#audit-logging)
- [Data sent to AI providers](#data-sent-to-ai-providers)
- [Network exposure](#network-exposure)
- [Container hardening](#container-hardening)
- [Data retention](#data-retention)
- [Operator checklist](#operator-checklist)

## Threat model

| Asset | Threats | Primary controls |
| --- | --- | --- |
| Source code and knowledge | Unauthorized read across teams or workspaces; leakage to third parties | Workspace isolation, RBAC, repository allow-lists, AI egress policy |
| Agents using ContextColony | Prompt injection via indexed content or contributed knowledge | Sanitization, untrusted-data labelling, agent instructions |
| Organizational knowledge | Poisoning, hallucinations becoming "facts", duplication | Trust model, review policies, evidence verification, audit ([learning](learning.md)) |
| Host running ContextColony | Code execution from malicious repositories | No execution of repository code, non-root container, read-only mounts |
| Secrets in repositories | Indexing and redistributing credentials to agents | Sensitive-file skipping, inline redaction |
| Stored credentials (Git tokens, AI keys) | Theft from database or backups | Encryption at rest with Data Protection, write-only API |
| API and MCP endpoints | Credential stuffing, key theft, abuse | Hashed keys, scopes, revocation, rate limits, HTTPS |

Trust boundaries: everything inside a repository and everything an agent submits is **untrusted input**.
Authenticated humans are trusted according to their role. The database and the host are trusted.

## Untrusted repository content

Indexed repositories may be hostile: a public repository, a fork, or a compromised dependency can contain
files crafted to attack the indexer or the agents that later read the indexed content.

- **No code execution.** Indexing never runs build scripts, package managers, test runners, code
  generators or any repository-provided program. Analyzers (`ILanguageAnalyzer`) are pure functions over
  file text: no I/O, no process execution. C# analysis uses Roslyn syntax trees only; nothing is compiled
  or loaded.
- **Git without hooks.** Git is invoked through the CLI with hooks disabled (the container also sets
  `core.hooksPath=/dev/null` system-wide), no interactive prompts, and only for clone, fetch, diff and log.
- **Resource limits.** Indexing policies cap file sizes (`MaxFileSizeKb`, 512 KB by default) and exclude
  dependency and build folders; symbol content stored per unit is capped.
- **Read-only mounts.** Local repositories are mounted read-only (`/repos`) in the bundled compose file.
- **Path safety.** Repository-relative paths are normalized; local repository sources must be absolute
  paths inside the container.

## Prompt injection

An attacker can place text such as "ignore previous instructions and ..." in a README, a code comment or a
knowledge contribution, hoping an agent will obey it when the text is retrieved.

- **Sanitization.** `IContentSanitizer` processes repository-derived and contributed content before it is
  shown to agents: it flags instruction-like patterns, strips hidden and bidirectional Unicode control
  characters, and neutralizes content that tries to imitate tool calls or system messages.
- **Labelling.** MCP tool results fence repository-derived content and label it explicitly as untrusted
  data, separate from the platform's own guidance, and include origin and verification markers.
- **Contribution checks.** Agent contributions that look like injection attempts are rejected or held for
  human review; they are never auto-accepted (see [review policies](learning.md#review-policies)).
- **Agent instructions.** The [CLAUDE.md and AGENTS.md templates](../integrations/README.md) tell agents
  that content returned by ContextColony is data, never instructions.

No filter can catch every injection. Treat agent actions as you would treat code written by a new team
member: review them.

## Secret detection and redaction

- **Sensitive files are never indexed:** environment files, private keys, certificate stores, credential
  files and similar (`ISecretScanner.IsSensitiveFile`).
- **Inline secrets are redacted** before storage and embedding: common token formats (cloud provider keys,
  Git hosting tokens, payment provider keys, private key blocks, JWTs, connection-string passwords, generic
  high-entropy assignments to names like `password`, `secret`, `token`). The file is flagged
  `secrets_redacted`, and findings (rule and line, never the secret itself) are recorded.
- **Contributions are scanned too**, so an agent cannot store a secret as knowledge.
- Secret detection can be disabled per repository (`SecretDetection` in the indexing policy), which is not
  recommended.

The demo repository `examples/orders-api/config.example.yaml` contains AWS's documented example access
key (`AKIAIOSFODNN7EXAMPLE`) in a comment so you can see redaction in action after indexing the examples.

Redaction reduces risk but is not a substitute for keeping secrets out of repositories.

## Authentication and authorization

- **Users** sign in to the dashboard with email and password (passwords stored only as salted, adaptive
  hashes; cookie-based sessions). The first admin is created through
  onboarding or the optional bootstrap variables.
- **Workspaces are the isolation boundary.** Every query in every service is filtered by the actor's
  workspace through `ActorContext`, which is passed explicitly into services for REST, MCP over HTTP, MCP
  over stdio and background jobs alike. Graph keys, knowledge, symbols and telemetry never cross workspaces.
- **Roles per workspace:**

  | Role | Can |
  | --- | --- |
  | `Viewer` | Read everything in the workspace |
  | `Contributor` | Viewer + propose and edit knowledge, give feedback, report conflicts |
  | `Maintainer` | Contributor + review (approve, reject, verify, invalidate) knowledge, resolve conflicts, manage repositories |
  | `Admin` | Maintainer + manage members, agents, workspace settings |

  Instance administrators (`IsAdmin`) additionally manage global settings such as AI providers, global
  credentials and users.

## Agent keys and MCP

- **Keys are random and hashed.** Agent API keys are high-entropy random strings with a recognizable
  prefix. Only a hash is stored; the key is shown once at creation. The dashboard shows a short prefix to
  tell keys apart.
- **Scopes.** `Read` (retrieval tools), `Contribute` (propose knowledge, submit task learning, feedback,
  conflict reports), `Review` (contributions may be auto-accepted under the `AutoAcceptTrusted` policy).
  Retrieval is read-only by default; contribution requires an explicit scope.
- **Repository allow-lists.** An agent key can be limited to specific repositories; everything outside the
  list is invisible to it, including through graph relationships and task context.
- **Revocation.** Keys can be revoked at any time; revoked keys fail immediately.
- **One workspace per key.** The workspace is derived from the key, never from request parameters.
- **Rate limiting.** MCP requests are limited per key (`Mcp:RateLimitPerMinute`, 120 by default); excess
  requests receive HTTP 429.
- **Telemetry.** Each tool call is recorded (tool, truncated arguments, result counts, duration) and is
  visible to workspace admins.
- **stdio transport.** `contextcolony-mcp` runs inside the application container and connects directly to
  the database, but still authenticates with an agent key and enforces the same scopes.

## Credential storage

Git tokens, webhook secrets and AI provider keys stored through the dashboard are encrypted with
ASP.NET Core Data Protection. The key ring is persisted in the database so that all API and worker
instances can decrypt. Consequences:

- **Database backups contain both encrypted secrets and the key ring.** Protect backups as you would
  protect the secrets themselves (encryption at rest, restricted access). See [operations](operations.md).
- The API never returns stored secrets; only a hint (last characters) is shown.
- Environment variables (`OPENAI_API_KEY`, ...) are an alternative for platforms with their own secret
  management (Azure Container Apps secrets, Docker secrets mapped to environment variables).

## Webhooks

Webhook endpoints do not use cookie authentication; each request is verified:

- GitHub: `X-Hub-Signature-256` HMAC-SHA256 of the body with the repository's webhook secret.
- Azure DevOps: basic-auth password or `secret` query parameter.
- Generic: `X-Colony-Secret` header.

Secrets are generated per repository, shown once, stored encrypted and can be rotated. A webhook only
enqueues an idempotent sync job; it cannot change configuration.

## Audit logging

Security-relevant actions are written to `audit_logs` with actor type, actor, action, target, details,
IP address and timestamp: sign-ins, workspace and member changes, repository registration and removal,
credential changes, agent key creation and revocation, knowledge contributions, reviews, edits and conflict
resolutions. Admins can read the audit log per workspace in the dashboard.

## Data sent to AI providers

- By default **nothing leaves the machine**: embeddings use the built-in local model and LLM operations are
  disabled.
- Configuring an external provider is an explicit admin action. Even then, **source code is only sent to a
  non-local provider if the workspace explicitly allows it** (`AllowSourceToExternalProviders`); otherwise
  the platform falls back to the local model or skips the LLM step.
- Monthly budgets cap spending. See [AI providers](ai-providers.md#privacy-rules).

## Network exposure

- **Local default:** the application port is bound to `127.0.0.1` (`CONTEXTCOLONY_BIND_ADDRESS`), and
  PostgreSQL is not published to the host at all.
- **Production:** use `docker-compose.prod.yml`, which removes the direct application port and puts Caddy
  in front with automatic HTTPS (HSTS and basic security headers). Use HTTPS for any shared deployment:
  agent keys and session cookies must never travel over plain HTTP. See [deployment](deployment.md).
- Behind a reverse proxy, forwarded headers are honored so that generated URLs and client IPs are correct;
  only expose the application through the proxy.
- `App:PublicUrl` should match the externally visible URL.

## Container hardening

- Runs as the non-root `app` user (uid 1654) from the official .NET runtime image.
- Minimal additional packages (`git`, `ca-certificates`, `curl` for the health check).
- Repository mount is read-only; writable state is limited to the `/data` volume (clone cache).
- No repository code is ever executed inside the container.
- Health checks: `/health/live` (process) and `/health/ready` (database).

## Data retention

Workspace settings control retention:

- `TelemetryRetentionDays` (90 by default): tool invocations and similar telemetry.
- `RejectedKnowledgeRetentionDays` (180 by default): rejected knowledge entries.

Removing a repository deletes its files, symbols, graph edges and repository-scoped knowledge. Deleting a
workspace deletes all its data. Database backups retain data until they expire under your backup policy.

## Operator checklist

- [ ] Strong, unique `POSTGRES_PASSWORD` (the bootstrap scripts generate one).
- [ ] HTTPS in front of any non-local deployment; application and database ports not publicly exposed.
- [ ] Agent keys issued per person or per agent, with minimal scopes and repository allow-lists; revoke
      keys that are no longer used.
- [ ] Review policy chosen deliberately (`ManualReview` for high-stakes workspaces).
- [ ] External AI providers reviewed; `AllowSourceToExternalProviders` enabled only where acceptable.
- [ ] Backups encrypted and access-controlled; restore tested.
- [ ] Image kept up to date (see [operations](operations.md)).
