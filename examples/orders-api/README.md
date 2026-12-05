# orders-api

Order management service for the Acme demo ecosystem. C# / ASP.NET Core (.NET 10), PostgreSQL, RabbitMQ.

## Endpoints

| Method | Route | Notes |
| --- | --- | --- |
| GET | `/api/orders?customerId=…` | List a customer's orders (`OrdersController.List`) |
| GET | `/api/orders/{id}` | Order details (`OrdersController.Get`) |
| POST | `/api/orders` | Create an order; body `CreateOrderRequest`, returns `OrderDto` (`201`, or `202` when held for approval) |
| GET | `/api/orders/{id}/status` | Minimal API; used by storefront-web and catalog-service |

## Data

- Table `orders` (EF Core entity `Order`, `ToTable("orders")`) and `outbox_messages`.

## Events

- Publishes `order-created` (payload `OrderCreated`) through the transactional outbox. Consumed by **billing-worker**.

## External integrations

- Stripe: `POST https://api.stripe.com/v1/payment_intents` to charge non-approval orders.

## Configuration

See `appsettings.json` and `config.example.yaml` (placeholders only). Real secrets come from environment variables.

## Run

```bash
dotnet run
# or
docker build -t orders-api . && docker run -p 8080:8080 orders-api
```
