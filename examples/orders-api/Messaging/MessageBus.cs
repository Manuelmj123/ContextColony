using System.Text;
using System.Text.Json;
using RabbitMQ.Client;

namespace Acme.Orders.Messaging;

public static class Topics
{
    public const string OrderCreated = "order-created";
}

/// <summary>Thin publish abstraction (MassTransit-like) so handlers never talk to RabbitMQ directly.</summary>
public interface IMessageBus
{
    Task PublishAsync<T>(string topic, T message, CancellationToken ct = default);
}

public sealed class RabbitMqMessageBus(IConfiguration configuration, ILogger<RabbitMqMessageBus> logger) : IMessageBus, IAsyncDisposable
{
    private IConnection? _connection;

    public async Task PublishAsync<T>(string topic, T message, CancellationToken ct = default)
    {
        _connection ??= await new ConnectionFactory { Uri = new Uri(configuration["RabbitMq:Url"]!) }.CreateConnectionAsync(ct);
        await using var channel = await _connection.CreateChannelAsync(cancellationToken: ct);
        await channel.ExchangeDeclareAsync(topic, ExchangeType.Fanout, durable: true, cancellationToken: ct);
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        await channel.BasicPublishAsync(topic, routingKey: "", body: body, cancellationToken: ct);
        logger.LogInformation("Published {Topic}", topic);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
    }
}
