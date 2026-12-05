# storefront-web

Customer-facing web shop for the Acme demo ecosystem. React 19 + TypeScript, built with Vite.

## What it talks to

| Call | Service | Client |
| --- | --- | --- |
| `GET /api/orders?customerId=…` | orders-api | `fetch` in `src/api/orders.ts` |
| `POST /api/orders` | orders-api | `fetch` in `src/api/orders.ts` |
| `GET /api/orders/{id}/status` | orders-api | `fetch` in `src/api/orders.ts` |
| `GET /api/catalog/products` | catalog-service | `axios` in `src/api/catalog.ts` |
| `GET /api/catalog/products/{id}` | catalog-service | `axios` in `src/api/catalog.ts` |

Base URLs come from `VITE_ORDERS_API_URL` and `VITE_CATALOG_API_URL` (empty = same origin behind the gateway).

## Conventions

- Money is always integer minor units (`priceMinor`, `totalMinor`) plus a currency code. Never use floats for money.
- Every `POST /api/orders` sends a fresh `Idempotency-Key` header so retries cannot create duplicate orders.
- A `202 Accepted` response from `POST /api/orders` means the order is held for manual approval
  (orders over 10,000 EUR) — show the "awaiting approval" message, do not treat it as an error.

## Run

```bash
npm install
npm run dev
```

Docker: `docker build -t storefront-web .` (serves the static build with nginx on port 80).
