// Client for the catalog-service (Python / FastAPI).
import axios from "axios";

export interface Product {
  id: string;
  sku: string;
  name: string;
  priceMinor: number;
  currency: string;
  inStock: boolean;
}

const catalog = axios.create({
  baseURL: import.meta.env.VITE_CATALOG_API_URL ?? "",
  timeout: 5000,
});

export async function listProducts(search?: string): Promise<Product[]> {
  const { data } = await catalog.get<Product[]>("/api/catalog/products", { params: { q: search } });
  return data;
}

export async function getProduct(productId: string): Promise<Product> {
  const { data } = await catalog.get<Product>(`/api/catalog/products/${productId}`);
  return data;
}
