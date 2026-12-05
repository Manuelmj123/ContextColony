# Contributing to orders-api

## Conventions

- **Money** is stored and transferred as `long` integer minor units (`TotalMinor`, `UnitPriceMinor`) plus an
  ISO-4217 currency code. Never use `decimal`/`double` in contracts.
- **Events** are published only through the outbox (see `docs/adr/0001-use-outbox-pattern.md`). Topic names are
  kebab-case constants in `Messaging/Topics` (e.g. `order-created`).
- **Writes** go through EF Core (`OrderDbContext`); **reads** that need speed use Dapper with explicit SQL in
  `OrderQueries`. Table names are snake_case plural (`orders`, `outbox_messages`).
- **Contracts** shared with other services live in the `Acme.Contracts` package; request/response records in
  `Contracts/` are `sealed record`s.
- **External calls** (Stripe) must send an `Idempotency-Key` and have a timeout of at most 10 seconds.

## Business rules

- EUR orders with a total above 10,000.00 EUR (`ManualApprovalThresholdMinor`) are not charged immediately:
  they get status `AwaitingApproval` and the API returns `202 Accepted`.
- An order needs at least one line.

## Pull requests

Keep PRs small, include tests for business-rule changes, and update the README endpoint table when routes change.
