// Client for the orders-api service (C# / ASP.NET Core).
// All money values are integer minor units (cents) — never floats.

export interface OrderLine {
  productId: string;
  quantity: number;
  unitPriceMinor: number;
}

export interface Order {
  id: string;
  customerId: string;
  status: "Pending" | "AwaitingApproval" | "Paid" | "Cancelled";
  currency: string;
  totalMinor: number;
  lines: OrderLine[];
  createdAt: string;
}

export interface CreateOrderRequest {
  customerId: string;
  currency: string;
  lines: OrderLine[];
}

const ORDERS_BASE = import.meta.env.VITE_ORDERS_API_URL ?? "";

export async function listOrders(customerId: string): Promise<Order[]> {
  const res = await fetch(`${ORDERS_BASE}/api/orders?customerId=${encodeURIComponent(customerId)}`, {
    method: "GET",
    credentials: "include",
  });
  if (!res.ok) throw new Error(`Failed to load orders (${res.status})`);
  return (await res.json()) as Order[];
}

export async function createOrder(request: CreateOrderRequest): Promise<Order> {
  const res = await fetch(`${ORDERS_BASE}/api/orders`, {
    method: "POST",
    credentials: "include",
    headers: { "Content-Type": "application/json", "Idempotency-Key": crypto.randomUUID() },
    body: JSON.stringify(request),
  });
  if (res.status === 202) {
    // Orders above the approval threshold are accepted but held for manual approval.
    return (await res.json()) as Order;
  }
  if (!res.ok) throw new Error(`Failed to create order (${res.status})`);
  return (await res.json()) as Order;
}

export async function getOrderStatus(orderId: string): Promise<{ id: string; status: Order["status"] }> {
  const res = await fetch(`${ORDERS_BASE}/api/orders/${orderId}/status`);
  if (!res.ok) throw new Error(`Failed to load order status (${res.status})`);
  return res.json();
}
