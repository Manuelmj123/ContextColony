using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;

namespace ContextColony.Tests.Indexing;

public class CSharpAnalyzerTests
{
    private const string Controller = """
        using Microsoft.AspNetCore.Mvc;

        namespace Orders.Api.Controllers;

        /// <summary>Manages customer orders.</summary>
        [ApiController]
        [Route("api/[controller]")]
        public class OrdersController : ControllerBase
        {
            /// <summary>Gets one order.</summary>
            [HttpGet("{id:int}")]
            [ProducesResponseType(typeof(OrderDto), 200)]
            public async Task<ActionResult<OrderDto>> GetAsync(int id, CancellationToken ct) => Ok();

            [HttpPost]
            public IActionResult Create([FromBody] CreateOrderRequest request) => Ok();

            [HttpDelete("~/admin/orders/{id}")]
            public IActionResult Purge(Guid id) => Ok();

            private void Helper() { }
        }

        public record OrderDto(Guid Id, decimal Total);
        public record CreateOrderRequest(string Sku, int Quantity);
        """;

    [Fact]
    public void Controller_endpoints_use_class_route_and_controller_token()
    {
        var r = AnalyzerTestKit.Analyze("src/Orders.Api/Controllers/OrdersController.cs", Controller);
        var endpoints = r.Endpoints().ToList();
        Assert.Contains(endpoints, e => e.Metadata!["method"] == "GET" && e.Metadata["route"] == "/api/Orders/{id:int}");
        Assert.Contains(endpoints, e => e.Metadata!["method"] == "POST" && e.Metadata["route"] == "/api/Orders" && e.Metadata["requestTypes"] == "CreateOrderRequest");
        Assert.Contains(endpoints, e => e.Metadata!["method"] == "DELETE" && e.Metadata["route"] == "/admin/orders/{id}");
        var get = endpoints.Single(e => e.Metadata!["method"] == "GET");
        Assert.Contains("OrderDto", get.Metadata!["responseTypes"]);
        Assert.Equal("OrdersController.GetAsync", get.Metadata["handler"]);

        var exposed = r.Keys(GraphEdgeKind.Exposes);
        Assert.Contains("endpoint:GET /api/orders/{}", exposed);
        Assert.Contains("endpoint:POST /api/orders", exposed);
        Assert.Contains("ASP.NET Core", r.ProfileHints.Frameworks);
    }

    [Fact]
    public void Types_methods_and_docs_are_extracted()
    {
        var r = AnalyzerTestKit.Analyze("src/Orders.Api/Controllers/OrdersController.cs", Controller);
        var cls = r.Symbols.Single(s => s.Kind == SymbolKind.Class && s.Name == "OrdersController");
        Assert.Equal("Orders.Api.Controllers.OrdersController", cls.FullyQualifiedName);
        Assert.Equal("Manages customer orders.", cls.DocComment);
        var method = r.Symbols.Single(s => s.Kind == SymbolKind.Method && s.Name == "GetAsync");
        Assert.Equal("Gets one order.", method.DocComment);
        Assert.StartsWith("public async Task<ActionResult<OrderDto>> GetAsync(int id", method.Signature);
        Assert.True(method.StartLine > cls.StartLine && method.EndLine <= cls.EndLine);
        var dto = r.Symbols.Single(s => s.Kind == SymbolKind.Record && s.Name == "OrderDto");
        Assert.Equal("true", dto.Metadata!["dto"]);
        Assert.Contains("Total:decimal", dto.Metadata["properties"]);
    }

    [Fact]
    public void Minimal_apis_with_groups_http_calls_ef_sql_messaging_and_externals()
    {
        const string program = """
            using MassTransit;
            using Microsoft.EntityFrameworkCore;

            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddDbContext<OrdersDb>(o => o.UseNpgsql("Host=orders-db;Database=orders"));
            var app = builder.Build();

            var orders = app.MapGroup("/api/orders").WithTags("Orders");
            orders.MapGet("/", async (OrdersDb db) => await db.Orders.ToListAsync());
            orders.MapGet("/{id:guid}", GetOrder).Produces<OrderDto>();
            orders.MapPost("/", async (CreateOrderRequest req, IPublishEndpoint bus) =>
            {
                await bus.Publish(new OrderCreated(Guid.NewGuid()));
                return TypedResults.Created("/api/orders/1", new OrderDto());
            });
            app.MapDelete("/api/admin/cache", () => Results.NoContent());
            app.Run();

            static async Task<IResult> GetOrder(Guid id, HttpClient http)
            {
                var products = await http.GetFromJsonAsync<List<ProductDto>>("api/catalog/products");
                await http.PostAsJsonAsync($"{_baseUrl}/api/catalog/products/{id}/reserve", new { });
                var charge = await http.PostAsync("https://api.stripe.com/v1/charges", null);
                return Results.Ok();
            }

            public class OrdersDb(DbContextOptions<OrdersDb> o) : DbContext(o)
            {
                public DbSet<Order> Orders => Set<Order>();
                public DbSet<Invoice> Invoices => Set<Invoice>();
                protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().ToTable("orders");
            }

            public class OrderRepository(System.Data.IDbConnection c)
            {
                public Task Archive() => c.ExecuteAsync("INSERT INTO order_archive SELECT * FROM orders WHERE created_at < now()");
                public Task Recalc() => c.ExecuteAsync("EXEC dbo.sp_recalculate_totals");
            }

            public class OrderShippedConsumer : IConsumer<OrderShipped>
            {
                public Task Consume(ConsumeContext<OrderShipped> context) => Task.CompletedTask;
            }

            public record OrderCreated(Guid Id);
            """;
        var r = AnalyzerTestKit.Analyze("src/Orders.Api/Program.cs", program);
        var exposed = r.Keys(GraphEdgeKind.Exposes);
        Assert.Contains("endpoint:GET /api/orders", exposed);
        Assert.Contains("endpoint:GET /api/orders/{}", exposed);
        Assert.Contains("endpoint:POST /api/orders", exposed);
        Assert.Contains("endpoint:DELETE /api/admin/cache", exposed);
        var post = r.Endpoints().Single(e => e.Metadata!["method"] == "POST");
        Assert.Equal("CreateOrderRequest", post.Metadata!["requestTypes"]);
        Assert.Contains("OrderDto", post.Metadata["responseTypes"]);
        var get = r.Endpoints().Single(e => e.Metadata!["route"] == "/api/orders/{id:guid}");
        Assert.Equal("GetOrder", get.Metadata!["handler"]);
        Assert.Contains("OrderDto", get.Metadata["responseTypes"]);

        var consumed = r.Keys(GraphEdgeKind.Consumes);
        Assert.Contains("endpoint:GET /api/catalog/products", consumed);
        Assert.Contains("endpoint:POST /api/catalog/products/{}/reserve", consumed);
        Assert.Contains(r.Facts(GraphEdgeKind.Calls), f => f.TargetKey == "external:api.stripe.com");

        var reads = r.Keys(GraphEdgeKind.Reads);
        var writes = r.Keys(GraphEdgeKind.Writes);
        Assert.Contains("table:orders", reads);
        Assert.Contains("table:invoices", writes);
        Assert.Contains("table:order_archive", writes);
        Assert.Contains(r.Facts(GraphEdgeKind.Calls), f => f.TargetKey == "sproc:sp_recalculate_totals");

        Assert.Contains("topic:order-created", r.Keys(GraphEdgeKind.Publishes));
        Assert.Contains("topic:order-shipped", r.Keys(GraphEdgeKind.Subscribes));
        Assert.Contains("PostgreSQL", r.ProfileHints.Databases);
        Assert.Contains("src/Orders.Api/Program.cs", r.ProfileHints.EntryPoints);
        Assert.Contains("Minimal APIs", r.ProfileHints.Frameworks);
    }

    [Fact]
    public void Refit_interfaces_are_consumers()
    {
        const string code = """
            using Refit;
            public interface ICatalogApi
            {
                [Get("/api/catalog/products/{id}")]
                Task<ProductDto> GetProduct(int id);
            }
            """;
        var r = AnalyzerTestKit.Analyze("src/Clients/ICatalogApi.cs", code);
        Assert.Contains("endpoint:GET /api/catalog/products/{}", r.Keys(GraphEdgeKind.Consumes));
        Assert.Empty(r.Keys(GraphEdgeKind.Exposes));
    }
}
