using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;

namespace ContextColony.Tests.Indexing;

public class TypeScriptAnalyzerTests
{
    [Fact]
    public void Fetch_axios_and_template_urls_become_consumed_endpoints()
    {
        const string code = """
            import axios from 'axios';
            import { useEffect, useState } from 'react';

            const API = import.meta.env.VITE_API_URL;
            const api = axios.create({ baseURL: API });

            /** Lists orders for the current customer. */
            export async function listOrders(): Promise<Order[]> {
              const res = await fetch('/api/orders');
              return res.json();
            }

            export const createOrder = async (order: NewOrder) => {
              // fetch('/api/ignored') in a comment must not count
              return fetch(`${API}/api/orders`, { method: 'POST', body: JSON.stringify(order) });
            };

            export function OrdersPage({ customerId }: Props) {
              const [orders, setOrders] = useState<Order[]>([]);
              useEffect(() => { api.get<Product[]>(`/api/catalog/products?customer=${customerId}`).then(r => r.data); }, []);
              return (<div className="orders">{orders.length}</div>);
            }

            export interface Order { id: string; total: number }
            export type NewOrder = { sku: string; quantity: number };
            """;
        var r = AnalyzerTestKit.Analyze("web/src/orders.tsx", code);
        var consumed = r.Keys(GraphEdgeKind.Consumes);
        Assert.Contains("endpoint:GET /api/orders", consumed);
        Assert.Contains("endpoint:POST /api/orders", consumed);
        Assert.Contains("endpoint:GET /api/catalog/products", consumed);
        Assert.DoesNotContain(consumed, k => k.Contains("ignored"));

        Assert.Contains(r.Symbols, s => s.Kind == SymbolKind.Component && s.Name == "OrdersPage");
        var fn = r.Symbols.Single(s => s.Kind == SymbolKind.Function && s.Name == "listOrders");
        Assert.Equal("Lists orders for the current customer.", fn.DocComment);
        Assert.Contains(r.Symbols, s => s.Kind == SymbolKind.Function && s.Name == "createOrder");
        Assert.Contains(r.Symbols, s => s.Kind == SymbolKind.Interface && s.Name == "Order");
        Assert.Contains(r.Symbols, s => s.Kind == SymbolKind.Record && s.Name == "NewOrder");
        Assert.Contains("React", r.ProfileHints.Frameworks);
    }

    [Fact]
    public void Express_routers_and_nest_controllers_expose_endpoints()
    {
        const string express = """
            const express = require('express');
            const app = express();
            const ordersRouter = express.Router();
            ordersRouter.get('/:id', (req, res) => res.json({}));
            ordersRouter.post('/', createOrder);
            app.use('/api/orders', ordersRouter);
            app.listen(3000);
            """;
        var r = AnalyzerTestKit.Analyze("server/index.js", express);
        var exposed = r.Keys(GraphEdgeKind.Exposes);
        Assert.Contains("endpoint:GET /api/orders/{}", exposed);
        Assert.Contains("endpoint:POST /api/orders", exposed);
        Assert.Empty(r.Keys(GraphEdgeKind.Consumes));
        Assert.Contains("server/index.js", r.ProfileHints.EntryPoints);

        const string nest = """
            import { Controller, Get, Post, Body, Param } from '@nestjs/common';

            @Controller('api/invoices')
            export class InvoicesController {
              @Get(':id')
              findOne(@Param('id') id: string) { return this.service.find(id); }

              @Post()
              async create(@Body() dto: CreateInvoiceDto) { return this.service.create(dto); }
            }
            """;
        var n = AnalyzerTestKit.Analyze("src/invoices/invoices.controller.ts", nest);
        Assert.Contains("endpoint:GET /api/invoices/{}", n.Keys(GraphEdgeKind.Exposes));
        Assert.Contains("endpoint:POST /api/invoices", n.Keys(GraphEdgeKind.Exposes));
        Assert.Contains(n.Endpoints(), e => e.Metadata!["handler"] == "findOne");
        Assert.Contains(n.Symbols, s => s.Kind == SymbolKind.Method && s.Name == "create" && s.ParentName == "InvoicesController");
    }
}

public class MessagingConventionTests
{
    [Fact]
    public void Amqp_consumer_with_imported_and_local_constants()
    {
        const string code = """
            import amqp from "amqplib";
            import { ORDER_CREATED } from "./events.js";
            const QUEUE = "billing-worker.order-created";
            const AUDIT = "audit-log";
            async function main() {
              const channel = await conn.createChannel();
              await channel.assertExchange(ORDER_CREATED, "fanout", { durable: true });
              await channel.assertQueue(QUEUE, { durable: true });
              await channel.bindQueue(QUEUE, ORDER_CREATED, "");
              await channel.consume(QUEUE, async (msg) => {});
              channel.publish(AUDIT, "", Buffer.from("x"));
            }
            """;
        var r = AnalyzerTestKit.Analyze("src/index.ts", code);
        Assert.Contains("topic:order-created", r.Keys(GraphEdgeKind.Subscribes));
        Assert.Contains("topic:billing-worker.order-created", r.Keys(GraphEdgeKind.Subscribes));
        Assert.Equal(["topic:audit-log"], r.Keys(GraphEdgeKind.Publishes));
    }

    [Fact]
    public void CSharp_outbox_rows_and_topic_constants_are_publishes()
    {
        const string code = """
            public class OrdersController(OrderDbContext db, IMessageBus bus)
            {
                public async Task Create(Order order)
                {
                    db.Outbox.Add(new OutboxMessage { Topic = Topics.OrderCreated, Payload = "{}" });
                    await bus.PublishAsync(Topics.OrderShipped, order);
                    await bus.PublishAsync(message.Topic, order);
                }
            }
            """;
        var r = AnalyzerTestKit.Analyze("Controllers/OrdersController.cs", code);
        var published = r.Keys(GraphEdgeKind.Publishes);
        Assert.Contains("topic:order-created", published);
        Assert.Contains("topic:order-shipped", published);
        Assert.Equal(2, published.Count);
    }
}

public class PythonAnalyzerTests
{
    [Fact]
    public void FastApi_router_prefix_models_sql_and_http_calls()
    {
        const string code = """"
            from fastapi import APIRouter, FastAPI
            from pydantic import BaseModel
            import requests

            router = APIRouter(prefix="/api/catalog")

            class Product(BaseModel):
                """A product in the catalog."""
                id: int
                name: str
                price: float

            class ProductRow(Base):
                __tablename__ = "products"
                id = Column(Integer, primary_key=True)

            @router.get("/products/{product_id}", response_model=Product)
            async def get_product(product_id: int) -> Product:
                """Fetch one product."""
                rows = db.execute("SELECT id, name FROM products WHERE id = :id")
                stock = requests.get(f"{INVENTORY_URL}/api/inventory/{product_id}")
                return rows

            @router.post("/products")
            def create_product(body: Product):
                return body

            app = FastAPI()
            app.include_router(router)
            """";
        var r = AnalyzerTestKit.Analyze("app/main.py", code);
        var exposed = r.Keys(GraphEdgeKind.Exposes);
        Assert.Contains("endpoint:GET /api/catalog/products/{}", exposed);
        Assert.Contains("endpoint:POST /api/catalog/products", exposed);
        var get = r.Endpoints().Single(e => e.Metadata!["method"] == "GET");
        Assert.Equal("get_product", get.Metadata!["handler"]);
        Assert.Equal("Product", get.Metadata["responseTypes"]);
        var post = r.Endpoints().Single(e => e.Metadata!["method"] == "POST");
        Assert.Equal("Product", post.Metadata!["requestTypes"]);

        Assert.Contains("endpoint:GET /api/inventory/{}", r.Keys(GraphEdgeKind.Consumes));
        Assert.Contains("table:products", r.Keys(GraphEdgeKind.Reads));
        var model = r.Symbols.Single(s => s.Name == "Product" && s.Kind == SymbolKind.Record);
        Assert.Equal("true", model.Metadata!["pydantic"]);
        Assert.Equal("A product in the catalog.", model.DocComment);
        var fn = r.Symbols.Single(s => s.Kind == SymbolKind.Function && s.Name == "get_product");
        Assert.Equal("Fetch one product.", fn.DocComment);
        Assert.Contains("FastAPI", r.ProfileHints.Frameworks);
    }
}

public class GoAndJvmAnalyzerTests
{
    [Fact]
    public void Go_routes_clients_and_topics()
    {
        const string code = """
            package main

            import (
                "net/http"
                "github.com/nats-io/nats.go"
            )

            // Invoice is a billing document.
            type Invoice struct {
                ID    string
                Total float64
            }

            func main() {
                mux := http.NewServeMux()
                mux.HandleFunc("GET /api/invoices/{id}", getInvoice)
                nc.Subscribe("order-created", onOrderCreated)
                resp, _ := http.Get(ordersURL + "/api/orders")
                _ = resp
                db.Exec(`INSERT INTO invoices (id, total) VALUES ($1, $2)`, id, total)
            }
            """;
        var r = AnalyzerTestKit.Analyze("cmd/billing/main.go", code);
        Assert.Contains("endpoint:GET /api/invoices/{}", r.Keys(GraphEdgeKind.Exposes));
        Assert.Contains("endpoint:GET /api/orders", r.Keys(GraphEdgeKind.Consumes));
        Assert.Contains("topic:order-created", r.Keys(GraphEdgeKind.Subscribes));
        Assert.Contains("table:invoices", r.Keys(GraphEdgeKind.Writes));
        var s = r.Symbols.Single(x => x.Kind == SymbolKind.Struct && x.Name == "Invoice");
        Assert.Equal("Invoice is a billing document.", s.DocComment);
        Assert.Contains("cmd/billing/main.go", r.ProfileHints.EntryPoints);
    }

    [Fact]
    public void Spring_controllers_and_kafka_listeners()
    {
        const string code = """
            package com.acme.shipping;

            import org.springframework.web.bind.annotation.*;

            @RestController
            @RequestMapping("/api/shipments")
            public class ShipmentController {
                @GetMapping("/{id}")
                public ResponseEntity<ShipmentDto> get(@PathVariable String id) { return null; }

                @PostMapping
                public ShipmentDto create(@RequestBody CreateShipment body) { return null; }

                @KafkaListener(topics = "order-created")
                public void onOrder(String payload) { }
            }
            """;
        var r = AnalyzerTestKit.Analyze("src/main/java/com/acme/shipping/ShipmentController.java", code);
        Assert.Contains("endpoint:GET /api/shipments/{}", r.Keys(GraphEdgeKind.Exposes));
        Assert.Contains("endpoint:POST /api/shipments", r.Keys(GraphEdgeKind.Exposes));
        Assert.Contains("topic:order-created", r.Keys(GraphEdgeKind.Subscribes));
        var post = r.Endpoints().Single(e => e.Metadata!["method"] == "POST");
        Assert.Equal("CreateShipment", post.Metadata!["requestTypes"]);
        Assert.Contains(r.Symbols, s => s.Kind == SymbolKind.Class && s.Name == "ShipmentController");
    }
}

public class SqlAnalyzerTests
{
    [Fact]
    public void Create_statements_become_symbols_and_owned_nodes()
    {
        const string sql = """
            -- Customer orders
            CREATE TABLE IF NOT EXISTS public.orders (
                id uuid PRIMARY KEY,
                customer_id uuid NOT NULL REFERENCES customers(id),
                total numeric(12,2) NOT NULL
            );

            CREATE VIEW order_totals AS SELECT customer_id, sum(total) FROM orders GROUP BY customer_id;

            CREATE OR REPLACE PROCEDURE archive_orders()
            LANGUAGE plpgsql AS $$
            BEGIN
                INSERT INTO orders_archive SELECT * FROM orders;
                DELETE FROM orders WHERE created_at < now() - interval '1 year';
            END;
            $$;
            """;
        var r = AnalyzerTestKit.Analyze("db/schema.sql", sql);
        var table = r.Symbols.Single(s => s.Kind == SymbolKind.Table);
        Assert.Equal("orders", table.Name);
        Assert.Equal("Customer orders", table.DocComment);
        Assert.Contains("total:numeric(12,2)", table.Metadata!["columns"]);
        Assert.Contains(r.Symbols, s => s.Kind == SymbolKind.View && s.Name == "order_totals");
        Assert.Contains(r.Symbols, s => s.Kind == SymbolKind.StoredProcedure && s.Name == "archive_orders");

        Assert.Contains(r.Facts, f => f.Edge == GraphEdgeKind.Contains && f.TargetKey == "table:orders" && f.SourceKey == null);
        Assert.Contains(r.Facts, f => f.Edge == GraphEdgeKind.Contains && f.TargetKey == "sproc:archive_orders");
        Assert.Contains(r.Facts, f => f.SourceKey == "sproc:archive_orders" && f.Edge == GraphEdgeKind.Writes && f.TargetKey == "table:orders_archive");
        Assert.Contains(r.Facts, f => f.SourceKey == "table:orders" && f.Edge == GraphEdgeKind.References && f.TargetKey == "table:customers");
        Assert.Contains("PostgreSQL", r.ProfileHints.Databases);
    }
}
