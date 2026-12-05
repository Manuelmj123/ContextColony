using System.Text.Json;
using ContextColony.Infrastructure.Events;
using Microsoft.AspNetCore.SignalR;
using Npgsql;

namespace ContextColony.Api.Realtime;

/// <summary>
/// Bridges Postgres <c>NOTIFY colony_events</c> to SignalR. Because every process (this Api, separately scaled
/// Worker containers, the stdio MCP server) publishes through the database, a single LISTEN connection per Api
/// instance sees everything — no message broker required. With several Api replicas each one listens and pushes
/// to its own connected browsers.
/// The connection is dedicated (LISTEN is per-session) and re-established with backoff after any failure.
/// </summary>
public sealed class PostgresEventListener(NpgsqlDataSource dataSource, IHubContext<EventsHub> hub, ILogger<PostgresEventListener> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var conn = await dataSource.OpenConnectionAsync(stoppingToken);
                conn.Notification += (_, e) => Forward(e.Payload);
                await using (var cmd = new NpgsqlCommand($"LISTEN {ColonyEventJson.Channel}", conn))
                    await cmd.ExecuteNonQueryAsync(stoppingToken);
                logger.LogInformation("Listening for colony events on channel {Channel}", ColonyEventJson.Channel);
                delay = TimeSpan.FromSeconds(1);

                while (!stoppingToken.IsCancellationRequested)
                {
                    // Wake up periodically to probe the connection; a dead TCP connection would otherwise block forever.
                    if (!await conn.WaitAsync(TimeSpan.FromSeconds(30), stoppingToken))
                    {
                        await using var ping = new NpgsqlCommand("SELECT 1", conn);
                        await ping.ExecuteScalarAsync(stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Event listener connection lost; reconnecting in {Delay}s", delay.TotalSeconds);
                try { await Task.Delay(delay, stoppingToken); } catch (OperationCanceledException) { return; }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
    }

    private void Forward(string payload)
    {
        ColonyEventEnvelope? envelope;
        try { envelope = JsonSerializer.Deserialize<ColonyEventEnvelope>(payload, ColonyEventJson.Options); }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Ignoring malformed event payload");
            return;
        }
        if (envelope is null || string.IsNullOrEmpty(envelope.Type)) return;

        var group = envelope.WorkspaceId is { } ws ? EventsHub.WorkspaceGroup(ws) : EventsHub.GlobalGroup;
        _ = hub.Clients.Group(group).SendAsync("event", envelope).ContinueWith(
            t => logger.LogDebug(t.Exception, "Failed to push event to SignalR"), TaskContinuationOptions.OnlyOnFaulted);
    }
}
