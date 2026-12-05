from fastapi import APIRouter, Depends, HTTPException
from pydantic import BaseModel
from sqlalchemy import select, text
from sqlalchemy.orm import Session

from .models import Product, get_session
from .orders_client import get_order_status

router = APIRouter(prefix="/api/catalog", tags=["catalog"])


class ProductOut(BaseModel):
    id: str
    sku: str
    name: str
    priceMinor: int
    currency: str
    inStock: bool


def to_out(p: Product) -> ProductOut:
    return ProductOut(id=p.id, sku=p.sku, name=p.name, priceMinor=p.price_minor, currency=p.currency, inStock=p.stock > 0)


@router.get("/products", response_model=list[ProductOut])
def list_products(q: str | None = None, session: Session = Depends(get_session)):
    stmt = select(Product).where(Product.active.is_(True)).order_by(Product.name).limit(200)
    if q:
        stmt = stmt.where(Product.name.ilike(f"%{q}%"))
    return [to_out(p) for p in session.scalars(stmt)]


@router.get("/products/{product_id}", response_model=ProductOut)
def get_product(product_id: str, session: Session = Depends(get_session)):
    product = session.get(Product, product_id)
    if product is None or not product.active:
        raise HTTPException(status_code=404, detail="Product not found")
    return to_out(product)


@router.get("/reservations/{order_id}")
async def reservation_status(order_id: str, session: Session = Depends(get_session)):
    """Stock is reserved while an order is Pending/AwaitingApproval and released when it is Cancelled."""
    status = await get_order_status(order_id)
    if status is None:
        raise HTTPException(status_code=404, detail="Unknown order")
    reserved = session.execute(
        text("SELECT count(*) FROM products WHERE active = true AND stock > 0")
    ).scalar_one()
    return {"orderId": order_id, "orderStatus": status, "reservationActive": status in ("Pending", "AwaitingApproval"), "activeProducts": reserved}
