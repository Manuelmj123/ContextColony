using Acme.Orders.Data;
using Microsoft.EntityFrameworkCore;

namespace Acme.Orders.Messaging;

/// <summary>Publishes outbox rows (e.g. order-created) to the message bus. At-least-once delivery.</summary>
public sealed class OutboxDispatcher(IServiceScopeFactory scopes, IMessageBus bus, ILogger<OutboxDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
            var pending = await db.Outbox.Where(m => m.DispatchedAt == null).OrderBy(m => m.Id).Take(50).ToListAsync(stoppingToken);
            foreach (var message in pending)
            {
                await bus.PublishAsync(message.Topic, message.Payload, stoppingToken);
                message.DispatchedAt = DateTimeOffset.UtcNow;
            }
            await db.SaveChangesAsync(stoppingToken);
            if (pending.Count == 0) await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            else logger.LogDebug("Dispatched {Count} outbox messages", pending.Count);
        }
    }
}
