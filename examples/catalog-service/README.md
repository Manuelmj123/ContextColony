# catalog-service

Product catalog for the Acme demo ecosystem. Python 3.13, FastAPI, SQLAlchemy 2, PostgreSQL.

## Endpoints

| Method | Route | Notes |
| --- | --- | --- |
| GET | `/api/catalog/products?q=…` | Active products, optional name search (used by storefront-web) |
| GET | `/api/catalog/products/{product_id}` | Single product |
| GET | `/api/catalog/reservations/{order_id}` | Stock reservation status for an order |

## Data

- Table `products` (SQLAlchemy model `Product`). Prices are integer minor units (`price_minor`) — same convention as orders-api.
- Inactive products (`active = false`) are never returned by the public endpoints.

## Dependencies on other services

- **orders-api**: `GET /api/orders/{id}/status` via `httpx` (`app/orders_client.py`), timeout 3 s.
  Stock stays reserved while an order is `Pending` or `AwaitingApproval`.

## Configuration

Environment variables (pydantic-settings): `DATABASE_URL`, `ORDERS_API_URL`, `ORDERS_API_TIMEOUT_SECONDS`.

## Run

```bash
pip install -r requirements.txt
uvicorn app.main:app --reload
```
