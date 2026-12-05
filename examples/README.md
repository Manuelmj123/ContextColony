# ContextColony demo ecosystem

This folder contains four small, **fictional** repositories ("Acme" is a placeholder company) that together form a
polyglot e-commerce system. They exist so you can try ContextColony end-to-end in a few minutes and watch it discover
relationships that cross repository and language boundaries.

They are plain folders (not git repositories) and are **not meant to be run as a working system** — the code is
realistic and the Dockerfiles are valid, but there is no shared compose file, broker or database wiring for them.
ContextColony never executes indexed code; it only reads these files.

| Repository | Language / stack | Role |
| --- | --- | --- |
| [`storefront-web`](storefront-web/) | TypeScript, React 19, Vite | Customer web shop (UI) |
| [`orders-api`](orders-api/) | C#, ASP.NET Core (.NET 10), EF Core + Dapper, RabbitMQ | Order management, payments |
| [`catalog-service`](catalog-service/) | Python 3.13, FastAPI, SQLAlchemy | Product catalog |
| [`billing-worker`](billing-worker/) | TypeScript, Node.js 22, amqplib, pg | Invoicing background worker |

## Relationships ContextColony should discover

```mermaid
flowchart LR
    SF[storefront-web] -- "GET/POST /api/orders<br/>GET /api/orders/{id}/status (fetch)" --> OA[orders-api]
    SF -- "GET /api/catalog/products (axios)" --> CS[catalog-service]
    CS -- "GET /api/orders/{id}/status (httpx)" --> OA
    OA -- "publishes order-created" --> T((order-created))
    T -- "subscribes" --> BW[billing-worker]
    OA -- "POST /v1/payment_intents" --> STRIPE[(api.stripe.com)]
    OA --- ORD[(table: orders)]
    CS --- PRD[(table: products)]
    BW --- INV[(table: invoices)]
```

| From | To | Evidence |
| --- | --- | --- |
| storefront-web | orders-api | `src/api/orders.ts` calls `GET /api/orders`, `POST /api/orders`, `GET /api/orders/${orderId}/status`; orders-api exposes them in `Controllers/OrdersController.cs` (`[Route("api/[controller]")]`) and `Program.cs` (`app.MapGet("/api/orders/{id}/status", ...)`) |
| storefront-web | catalog-service | `src/api/catalog.ts` (axios) calls `/api/catalog/products` and `/api/catalog/products/${productId}`; catalog-service exposes them in `app/routes.py` (`APIRouter(prefix="/api/catalog")`) |
| catalog-service | orders-api | `app/orders_client.py` calls `GET /api/orders/{order_id}/status` with httpx |
| orders-api | billing-worker | orders-api publishes `order-created` (`Messaging/MessageBus.cs`, outbox in `OrdersController`); billing-worker subscribes in `src/index.ts` |
| orders-api | Stripe (external) | `Payments/StripePaymentsClient.cs` posts to `https://api.stripe.com/v1/payment_intents` |
| orders-api | table `orders` | `ToTable("orders")` and raw SQL `SELECT ... FROM orders` in `Data/OrderDbContext.cs` |
| catalog-service | table `products` | `__tablename__ = "products"` in `app/models.py`, raw SQL in `app/routes.py` |
| billing-worker | table `invoices` | `INSERT INTO invoices ... ON CONFLICT (order_id) DO NOTHING` in `src/invoices.ts`, `schema.sql` |
| orders-api | package `Acme.Contracts` | NuGet reference in `OrdersApi.csproj` |

Route templates are written differently in each language (`{id}`, `${orderId}`, `{order_id}`) on purpose: the
platform normalizes them (e.g. to `endpoint:GET /api/orders/{}/status`) so a call in one repository meets the
endpoint exposed by another.

There is also knowledge for the learning pipeline to pick up: architecture decisions
(`orders-api/docs/adr/0001-use-outbox-pattern.md`, `billing-worker/docs/adr/0001-idempotent-invoicing.md`),
conventions (`orders-api/CONTRIBUTING.md`: money as integer minor units, outbox-only publishing), business rules
(EUR orders above 10,000 EUR require manual approval; 21% VAT; one invoice per order) and known issues
(`billing-worker/README.md`).

## Registering the examples

The default `docker-compose.yml` mounts `${REPOS_DIR:-./examples}` read-only at `/repos` inside the
`contextcolony` container. In the dashboard, add four repositories with provider **Local** and these sources:

| Name | Source |
| --- | --- |
| storefront-web | `/repos/storefront-web` |
| orders-api | `/repos/orders-api` |
| catalog-service | `/repos/catalog-service` |
| billing-worker | `/repos/billing-worker` |

Once indexing finishes, open the architecture graph to see the cross-repository edges, or ask an agent
connected through MCP something like *"Add a `discountCode` field to order creation — what else must change?"*
and look at what `get_task_context` / `analyze_change_impact` return.

To index your own code instead, set `REPOS_DIR` in `.env` to a directory that contains your repositories.

## Secret redaction demo

`orders-api/config.example.yaml` intentionally contains a comment with AWS's documented **example** access key
(`AKIAIOSFODNN7EXAMPLE`, not a real credential). It is there so you can see secret detection at work: the file is indexed
with the value redacted and flagged. Every other credential in these examples is the placeholder `CHANGE_ME`.
