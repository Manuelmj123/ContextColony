import amqp from "amqplib";
import { ORDER_CREATED, type OrderCreated } from "./events.js";
import { createInvoice } from "./invoices.js";

const QUEUE = "billing-worker.order-created";

async function main(): Promise<void> {
  const connection = await amqp.connect(process.env.RABBITMQ_URL ?? "amqp://localhost");
  const channel = await connection.createChannel();

  // Subscribe to the order-created fanout exchange declared by orders-api.
  await channel.assertExchange(ORDER_CREATED, "fanout", { durable: true });
  await channel.assertQueue(QUEUE, { durable: true });
  await channel.bindQueue(QUEUE, ORDER_CREATED, "");
  await channel.prefetch(10);

  await channel.consume(QUEUE, async (msg) => {
    if (!msg) return;
    try {
      const event = JSON.parse(msg.content.toString()) as OrderCreated;
      const created = await createInvoice(event);
      console.log(created ? `invoice issued for order ${event.orderId}` : `duplicate order-created for ${event.orderId} ignored`);
      channel.ack(msg);
    } catch (err) {
      console.error("failed to process order-created", err);
      channel.nack(msg, false, true);
    }
  });

  console.log(`billing-worker subscribed to ${ORDER_CREATED}`);
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});
