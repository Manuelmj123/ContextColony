import { useEffect, useState } from "react";
import { listProducts, type Product } from "../api/catalog";
import { formatMoney } from "../money";

export function ProductList({ onAdd }: { onAdd: (product: Product) => void }) {
  const [products, setProducts] = useState<Product[]>([]);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    listProducts().then(setProducts).catch((e: Error) => setError(e.message));
  }, []);

  if (error) return <p role="alert">{error}</p>;

  return (
    <ul className="products">
      {products.map((p) => (
        <li key={p.id}>
          <span>{p.name}</span>
          <span>{formatMoney(p.priceMinor, p.currency)}</span>
          <button disabled={!p.inStock} onClick={() => onAdd(p)}>
            Add to cart
          </button>
        </li>
      ))}
    </ul>
  );
}
