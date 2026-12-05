using ContextColony.Application.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ContextColony.Infrastructure.Events;

/// <summary>
/// Real-time events. Every process (Api, Worker, McpStdio) publishes through Postgres <c>NOTIFY</c>;
/// the Api holds a <c>LISTEN</c> connection and fans events out to SignalR. Using the database we already
/// depend on avoids introducing Redis/RabbitMQ just to bridge a separately scaled worker process.
/// </summary>
public static class EventsRegistration
{
    public static IServiceCollection AddColonyEvents(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton<IEventPublisher, PostgresEventPublisher>();
        return services;
    }
}

/// <summary>No-op publisher (useful for tests or tools that must not emit events).</summary>
public sealed class NullEventPublisher : IEventPublisher
{
    public Task PublishAsync(Guid? workspaceId, string eventType, object payload, CancellationToken ct = default) => Task.CompletedTask;
}
