"""Client for orders-api. Used to check whether a product is part of open (unpaid) orders."""

import httpx

from .config import settings


async def get_order_status(order_id: str) -> str | None:
    async with httpx.AsyncClient(base_url=settings.orders_api_url, timeout=settings.orders_api_timeout_seconds) as client:
        response = await client.get(f"/api/orders/{order_id}/status")
        if response.status_code == 404:
            return None
        response.raise_for_status()
        return response.json()["status"]
