import { useState } from "react";
import { ProductList } from "./components/ProductList";
import { Checkout } from "./components/Checkout";
import type { OrderLine } from "./api/orders";

export default function App() {
  const [lines, setLines] = useState<OrderLine[]>([]);
  return (
    <main>
      <h1>Acme Storefront</h1>
      <ProductList
        onAdd={(p) => setLines((ls) => [...ls, { productId: p.id, quantity: 1, unitPriceMinor: p.priceMinor }])}
      />
      <Checkout customerId="demo-customer" lines={lines} />
    </main>
  );
}
