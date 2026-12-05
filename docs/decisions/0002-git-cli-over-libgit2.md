# 0002. Git CLI over libgit2

- Status: Accepted
- Date: 2026-12-05

## Context

ContextColony clones and fetches repositories from GitHub, Azure DevOps and generic Git servers, computes
diffs between indexed commits and reads commit history. In .NET the usual options are LibGit2Sharp (native
libgit2 bindings) or invoking the `git` command-line tool.

Requirements: authenticated HTTPS with tokens, shallow and partial clones for large repositories, correct
behavior with modern Git features (protocol v2, sparse/partial clone, large repositories), a single image for
linux-amd64 and linux-arm64, and never executing repository-provided code such as hooks.

## Decision

Use the `git` CLI, installed in the runtime image, through a thin service (`IGitService`) that:

- runs only the operations needed (clone, fetch, reset, ls-files, diff, log) with argument arrays (no shell);
- disables hooks (`core.hooksPath=/dev/null`, also set system-wide in the image) and interactive prompts
  (`GIT_TERMINAL_PROMPT=0`);
- passes credentials per command (for example through an HTTP authorization header option) rather than
  persisting them in remote URLs or credential stores;
- parses porcelain / machine-readable output.

Local repositories that are plain folders (not git repositories) are supported without git, using content
hashes to detect changes.

## Consequences

- Full compatibility with real-world Git servers and features, maintained by the Git project.
- No native library to ship per platform; the image installs `git` from the distribution.
- Process spawning has overhead, but indexing is dominated by analysis, not by Git calls.
- Output parsing must be robust; tests cover the parsers.
- The image depends on the `git` package; non-container deployments need Git installed.

## Alternatives considered

- **LibGit2Sharp:** in-process and convenient, but native binaries per platform, lagging support for newer
  protocol features and partial clone, and historically slower releases.
- **Provider REST APIs only (GitHub/Azure DevOps APIs):** no clone needed, but provider-specific, rate
  limited, and unsuitable for generic Git servers and incremental diffs at scale.
