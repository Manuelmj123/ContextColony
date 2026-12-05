/** Topic published by orders-api through its transactional outbox. */
export const ORDER_CREATED = "order-created";

/** Mirrors Acme.Orders.Contracts.OrderCreated in orders-api. Amounts are integer minor units. */
export interface OrderCreated {
  orderId: string;
  customerId: string;
  currency: string;
  totalMinor: number;
  createdAt: string;
}
