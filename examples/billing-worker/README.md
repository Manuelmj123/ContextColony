# billing-worker

Background worker that issues invoices for the Acme demo ecosystem. Node.js 22 + TypeScript, RabbitMQ, PostgreSQL.

## Responsibilities

- Subscribes to the **`order-created`** event (fanout exchange declared by orders-api, queue `billing-worker.order-created`).
- Writes one row per order to the **`invoices`** table (`schema.sql`), computing VAT on top of the order total.

## Business rules

- VAT is 21% of the net total (demo flat rate), rounded half-up on minor units.
- One invoice per order — enforced by `UNIQUE (order_id)` and `ON CONFLICT DO NOTHING` (see `docs/adr/0001-idempotent-invoicing.md`).
- Orders held for manual approval in orders-api are still invoiced when created; payment is collected later.

## Configuration

| Variable | Purpose |
| --- | --- |
| `DATABASE_URL` | Postgres connection string for the billing database |
| `RABBITMQ_URL` | AMQP URL of the shared broker |

## Known issues

- **Duplicate invoices before v1.2.0**: versions before 1.2.0 inserted without `ON CONFLICT`, so broker
  redeliveries created duplicate invoices. Fixed by ADR 0001; run `SELECT order_id, count(*) FROM invoices GROUP BY 1 HAVING count(*) > 1`
  to find leftovers from that period.
- **Zero-decimal currencies (JPY, KRW)**: `vatMinor` assumes two-decimal currencies when rounding; for JPY the
  VAT can be off by one yen on some totals. Workaround: invoices in JPY are reviewed manually by finance.
- **Poison messages are requeued forever**: a malformed `order-created` payload is nacked with requeue and
  loops. A dead-letter exchange is planned.

## Run

```bash
npm install && npm run build
DATABASE_URL=postgres://billing:CHANGE_ME@localhost:5432/billing RABBITMQ_URL=amqp://localhost npm start
```
