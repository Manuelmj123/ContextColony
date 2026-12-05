using Dapper;
using Microsoft.EntityFrameworkCore;

namespace Acme.Orders.Data;

public enum OrderStatus { Pending, AwaitingApproval, Paid, Cancelled }

public class Order
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string CustomerId { get; set; } = "";
    public OrderStatus Status { get; set; } = OrderStatus.Pending;
    public string Currency { get; set; } = "EUR";
    public long TotalMinor { get; set; }
    public string LinesJson { get; set; } = "[]";
    public string? PaymentIntentId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class OutboxMessage
{
    public long Id { get; set; }
    public string Topic { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DispatchedAt { get; set; }
}

public class OrderDbContext(DbContextOptions<OrderDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(e =>
        {
            e.ToTable("orders");
            e.HasKey(o => o.Id);
            e.Property(o => o.Status).HasConversion<string>();
            e.Property(o => o.LinesJson).HasColumnType("jsonb");
            e.HasIndex(o => o.CustomerId);
        });
        modelBuilder.Entity<OutboxMessage>(e => e.ToTable("outbox_messages"));
    }
}

/// <summary>Read-side queries use Dapper with hand-written SQL for speed.</summary>
public class OrderQueries(OrderDbContext db)
{
    public async Task<string?> GetStatusAsync(Guid id, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        return await conn.QuerySingleOrDefaultAsync<string>(
            new CommandDefinition("SELECT status FROM orders WHERE id = @id", new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Order>> ListForCustomerAsync(string customerId, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        var rows = await conn.QueryAsync<Order>(new CommandDefinition(
            "SELECT id, customer_id AS CustomerId, status, currency, total_minor AS TotalMinor, created_at AS CreatedAt " +
            "FROM orders WHERE customer_id = @customerId ORDER BY created_at DESC LIMIT 100",
            new { customerId }, cancellationToken: ct));
        return rows.ToList();
    }
}
