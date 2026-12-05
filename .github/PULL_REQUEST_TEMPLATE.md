## Summary

<!-- What does this change and why? Link issues with "Fixes #123". -->

## Type of change

- [ ] Bug fix
- [ ] New feature / extension (analyzer, Git provider, AI provider, retrieval strategy, MCP tool, integration)
- [ ] Documentation
- [ ] Refactoring / maintenance
- [ ] Breaking change (configuration, API, MCP tool contract or database schema)

## How was this tested?

<!-- Unit/integration tests, manual steps with `docker compose up`, MCP client used, ... -->

## Checklist

- [ ] `dotnet build` and `dotnet test` pass locally
- [ ] Dashboard changes: `npm run lint`, `npm run typecheck` and `npm run build` pass in `web/`
- [ ] Database schema changes include an EF Core migration
- [ ] No secrets, credentials, private code or personal data in code, tests, fixtures or screenshots
- [ ] Indexed repository content is still treated as untrusted (no code execution, sanitized before reaching agents)
- [ ] Workspace isolation and permission checks apply to new queries/endpoints/tools
- [ ] Docs updated (`docs/`, `README.md`, `CHANGELOG.md` under "Unreleased")
