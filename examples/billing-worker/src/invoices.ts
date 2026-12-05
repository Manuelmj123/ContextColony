import pg from "pg";
import type { OrderCreated } from "./events.js";

const pool = new pg.Pool({ connectionString: process.env.DATABASE_URL });

/** VAT is applied on top of the order total; rate is per currency region (demo: flat 21%). */
export const VAT_RATE = 0.21;

export function vatMinor(totalMinor: number): number {
  // Round half-up on minor units. See README "Known issues" for zero-decimal currencies.
  return Math.round(totalMinor * VAT_RATE);
}

/**
 * Idempotent: order-created is delivered at-least-once, so a unique constraint on order_id
 * plus ON CONFLICT DO NOTHING guarantees one invoice per order (ADR 0001).
 */
export async function createInvoice(event: OrderCreated): Promise<boolean> {
  const vat = vatMinor(event.totalMinor);
  const result = await pool.query(
    `INSERT INTO invoices (order_id, customer_id, currency, net_minor, vat_minor, gross_minor, issued_at)
     VALUES ($1, $2, $3, $4, $5, $6, now())
     ON CONFLICT (order_id) DO NOTHING`,
    [event.orderId, event.customerId, event.currency, event.totalMinor, vat, event.totalMinor + vat],
  );
  return (result.rowCount ?? 0) > 0;
}

export async function countInvoicesForCustomer(customerId: string): Promise<number> {
  const { rows } = await pool.query("SELECT count(*)::int AS n FROM invoices WHERE customer_id = $1", [customerId]);
  return rows[0].n;
}
