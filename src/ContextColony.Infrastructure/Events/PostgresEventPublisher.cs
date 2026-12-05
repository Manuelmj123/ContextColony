using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ContextColony.Application.Abstractions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ContextColony.Infrastructure.Events;

/// <summary>Wire format of an event on the <c>colony_events</c> channel and on the SignalR "event" message.</summary>
public sealed record ColonyEventEnvelope(string Type, Guid? WorkspaceId, JsonNode? Payload, DateTimeOffset At);

public static class ColonyEventJson
{
    /// <summary>Postgres channel name used for LISTEN/NOTIFY.</summary>
    public const string Channel = "colony_events";

    /// <summary>NOTIFY payloads must be &lt; 8000 bytes; we stay comfortably below.</summary>
    public const int MaxPayloadBytes = 7680;

    /// <summary>camelCase + string enums, same as the REST API.</summary>
    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    /// <summary>
    /// Serializes an envelope, shrinking the payload if the result would exceed the NOTIFY limit:
    /// first only top-level scalar properties are kept (strings capped), then the payload is dropped entirely.
    /// Consumers treat <c>payload.truncated == true</c> as "refetch from the API".
    /// </summary>
    public static string Serialize(string type, Guid? workspaceId, object? payload, DateTimeOffset at)
    {
        JsonNode? node = payload is null ? null : JsonSerializer.SerializeToNode(payload, payload.GetType(), Options);
        var json = JsonSerializer.Serialize(new ColonyEventEnvelope(type, workspaceId, node, at), Options);
        if (Encoding.UTF8.GetByteCount(json) <= MaxPayloadBytes) return json;

        var slim = new JsonObject { ["truncated"] = true };
        if (node is JsonObject obj)
        {
            foreach (var (key, value) in obj)
            {
                if (value is JsonValue v)
                {
                    if (v.TryGetValue<string>(out var s)) slim[key] = s.Length > 200 ? s[..200] + "…" : s;
                    else slim[key] = v.DeepClone();
                }
            }
        }
        json = JsonSerializer.Serialize(new ColonyEventEnvelope(type, workspaceId, slim, at), Options);
        if (Encoding.UTF8.GetByteCount(json) <= MaxPayloadBytes) return json;
        return JsonSerializer.Serialize(new ColonyEventEnvelope(type, workspaceId, new JsonObject { ["truncated"] = true }, at), Options);
    }
}

/// <summary>
/// Publishes events with <c>SELECT pg_notify('colony_events', json)</c>. Fire-and-forget semantics:
/// a failed notification is logged but never fails the business operation that produced it.
/// </summary>
public sealed class PostgresEventPublisher(NpgsqlDataSource dataSource, ILogger<PostgresEventPublisher> logger) : IEventPublisher
{
    public async Task PublishAsync(Guid? workspaceId, string eventType, object payload, CancellationToken ct = default)
    {
        try
        {
            var json = ColonyEventJson.Serialize(eventType, workspaceId, payload, DateTimeOffset.UtcNow);
            await using var cmd = dataSource.CreateCommand("SELECT pg_notify(@channel, @payload)");
            cmd.Parameters.AddWithValue("channel", ColonyEventJson.Channel);
            cmd.Parameters.AddWithValue("payload", json);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to publish event {EventType}", eventType);
        }
    }
}
