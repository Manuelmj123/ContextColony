# ADR 0001: Use the transactional outbox pattern for order events

- Status: Accepted
- Deciders: Orders team
- Date: 2025-03-14

## Context

When an order is created, `billing-worker` must be told via the `order-created` event so it can issue an invoice.
Publishing directly to RabbitMQ inside the request handler caused two classes of incidents:

1. The database commit succeeded but the publish failed (broker restart) — the order was never invoiced.
2. The publish succeeded but the transaction rolled back — billing invoiced an order that does not exist.

## Decision

Write the event to an `outbox_messages` table in the **same transaction** as the `orders` row.
A background `OutboxDispatcher` publishes pending rows to the `order-created` exchange and marks them dispatched.

## Consequences

- Delivery is **at-least-once**. Consumers (billing-worker) MUST be idempotent on `orderId`.
- Events can be delayed by a few seconds when the dispatcher is backed up.
- Never call `IMessageBus.PublishAsync` directly from controllers; always add an `OutboxMessage`.
