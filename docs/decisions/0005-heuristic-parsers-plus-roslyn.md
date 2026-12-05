# 0005. Roslyn for C#, heuristic analyzers for other languages

- Status: Accepted
- Date: 2026-12-05

## Context

ContextColony must index polyglot ecosystems (C#, TypeScript/JavaScript, Python, Go, Java, SQL,
configuration and documentation) and extract structural units (classes, functions, endpoints, tables,
events) and relationships (HTTP calls, SQL usage, message publishing, package dependencies).

Tree-sitter is the obvious general-purpose parser, but using it from .NET means shipping native grammar and
runtime libraries for every target platform: linux-x64 and linux-arm64 (glibc), musl-based Alpine
variants, Windows and macOS for contributors running locally. Community .NET bindings are thinly
maintained, native crashes take down the process, and each grammar adds build complexity. The product
must ship as a single multi-architecture image and be easy to contribute to.

What the platform needs from most languages is not a full syntax tree but reliable detection of
declarations and of framework idioms (route attributes, decorators, `fetch`/`axios`/`httpx` calls,
`ToTable`, SQL statements, topic names).

## Decision

- **C#:** use Roslyn (`Microsoft.CodeAnalysis.CSharp`) syntax trees: fully managed, precise, and the
  primary ecosystem of the project.
- **Other languages:** purpose-built heuristic analyzers in managed code, using a shared lexer that
  understands comments and string literals (including template literals and f-strings), plus targeted
  patterns for each framework idiom.
- Analyzers implement `ILanguageAnalyzer` and must be pure (no I/O, no code execution). They emit symbols
  with line ranges, graph facts with confidence and evidence, and profile hints.
- **Tree-sitter remains a future extension:** a contributor can add a tree-sitter-backed `ILanguageAnalyzer`
  behind the same interface, shipped as an optional package once portable native binaries are practical.

## Consequences

- One managed build for all platforms; no native dependencies in the analysis path.
- Heuristic analyzers are less precise than full parsers on unusual code (deeply nested generics, macros,
  dynamic route construction). Facts carry a confidence so uncertain matches rank lower.
- Adding a language is approachable: implement one interface and test it with sample files.

## Alternatives considered

- **Tree-sitter everywhere:** best uniform precision, but native-binary portability and maintenance costs
  outweigh the benefit for the current scope.
- **Language servers (LSP):** need each language toolchain installed and often execute project code
  (build systems, package restore), which violates the no-execution rule.
- **Fixed-size text chunking only:** simple, but loses structure, endpoints and relationships, which are
  the core of cross-repository knowledge.
