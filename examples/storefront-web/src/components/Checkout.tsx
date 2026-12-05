import { useState } from "react";
import { createOrder, type Order, type OrderLine } from "../api/orders";
import { formatMoney } from "../money";

export function Checkout({ customerId, lines }: { customerId: string; lines: OrderLine[] }) {
  const [order, setOrder] = useState<Order | null>(null);
  const [busy, setBusy] = useState(false);
  const total = lines.reduce((sum, l) => sum + l.unitPriceMinor * l.quantity, 0);

  async function submit() {
    setBusy(true);
    try {
      setOrder(await createOrder({ customerId, currency: "EUR", lines }));
    } finally {
      setBusy(false);
    }
  }

  if (order?.status === "AwaitingApproval") {
    return <p>Your order {order.id} was received and is awaiting manual approval.</p>;
  }
  if (order) return <p>Thank you! Order {order.id} is {order.status.toLowerCase()}.</p>;

  return (
    <div className="checkout">
      <p>Total: {formatMoney(total, "EUR")}</p>
      <button onClick={submit} disabled={busy || lines.length === 0}>
        Place order
      </button>
    </div>
  );
}
