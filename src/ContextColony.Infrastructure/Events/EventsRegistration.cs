using ContextColony.Application.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ContextColony.Infrastructure.Events;

// OWNER: api agent. Replace the null publisher with a Postgres NOTIFY based publisher.
public static class EventsRegistration
{
    public static IServiceCollection AddColonyEvents(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton<IEventPublisher, NullEventPublisher>();
        return services;
    }
}

public sealed class NullEventPublisher : IEventPublisher
{
    public Task PublishAsync(Guid? workspaceId, string eventType, object payload, CancellationToken ct = default) => Task.CompletedTask;
}
