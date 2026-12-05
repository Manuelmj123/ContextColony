# ADR 0001: Idempotent invoicing keyed on order id

- Status: Accepted
- Date: 2025-04-02

## Context

orders-api publishes `order-created` through a transactional outbox, which guarantees **at-least-once** delivery.
RabbitMQ can also redeliver a message when the worker crashes before acking. In March 2025 a broker failover
redelivered ~300 messages and customers received duplicate invoices.

## Decision

- `invoices.order_id` has a `UNIQUE` constraint.
- Invoices are written with `INSERT ... ON CONFLICT (order_id) DO NOTHING`.
- A message is acked only after the insert (or the no-op) succeeds; failures are nacked and requeued.

## Consequences

- Processing the same `order-created` event any number of times produces exactly one invoice.
- Corrections to an invoice cannot be done by re-sending the event; they require a credit note (out of scope).
