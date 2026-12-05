using Acme.Orders.Data;
using Acme.Orders.Messaging;
using Acme.Orders.Payments;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<OrderDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("Orders")));
builder.Services.AddScoped<OrderQueries>();
builder.Services.AddSingleton<IMessageBus, RabbitMqMessageBus>();
builder.Services.AddHostedService<OutboxDispatcher>();
builder.Services.AddHttpClient<StripePaymentsClient>(c =>
{
    c.BaseAddress = new Uri("https://api.stripe.com/");
    c.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddControllers();

var app = builder.Build();

app.MapControllers();

// Lightweight status endpoint polled by storefront-web and catalog-service.
app.MapGet("/api/orders/{id}/status", async (Guid id, OrderQueries queries, CancellationToken ct) =>
{
    var status = await queries.GetStatusAsync(id, ct);
    return status is null ? Results.NotFound() : Results.Ok(new { id, status });
});

app.MapGet("/healthz", () => Results.Ok("ok"));

app.Run();
