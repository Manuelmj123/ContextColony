using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ContextColony.Application.Abstractions;
using ContextColony.Application.Knowledge;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace ContextColony.Mcp.Tools;

/// <summary>
/// Cross-cutting pipeline for every MCP tool call: authenticate → authorize scope → run → cap output →
/// record telemetry (<see cref="ToolInvocation"/>) → publish <see cref="ColonyEvents.AgentActivity"/>.
/// Errors are converted into short, friendly <see cref="McpException"/> messages (the SDK turns these into
/// tool results with <c>isError=true</c>) — stack traces never reach the agent.
/// </summary>
public sealed class McpToolRunner(
    IMcpActorAccessor actorAccessor,
    IServiceScopeFactory scopeFactory,
    IEventPublisher events,
    ILogger<McpToolRunner> logger)
{
    public const string Channel = "mcp";
    private const int MaxArgumentChars = 2000;

    private static readonly JsonSerializerOptions ArgsJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Scope required by a tool. Feedback is allowed with Read: rating knowledge is part of consuming it.</summary>
    public enum Requirement { Read, Contribute }

    public async Task<string> RunAsync(
        string tool, object? arguments, Requirement requirement,
        Func<ActorContext, CancellationToken, Task<ToolOutput>> body, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var actor = await actorAccessor.GetActorAsync(ct);
        if (actor is null)
            throw new McpException("Not authenticated: a valid, non-revoked ContextColony agent API key is required (Authorization: Bearer cc_… or CONTEXTCOLONY_API_KEY).");

        ToolOutput? output = null;
        string? error = null;
        try
        {
            if (!actor.CanRead)
                throw new McpToolInputException("Permission denied: this agent key does not have the Read scope.");
            if (requirement == Requirement.Contribute && !actor.CanContribute)
                throw new McpToolInputException($"Permission denied: '{tool}' requires the Contribute scope. Ask a workspace maintainer to grant it in the ContextColony dashboard (Agents page). Read-only tools remain available.");
            output = await body(actor, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (McpToolInputException ex) { error = ex.Message; }
        catch (KeyNotFoundException ex) { error = "Not found: " + ex.Message; }
        catch (UnauthorizedAccessException ex) { error = "Permission denied: " + ex.Message; }
        catch (ArgumentException ex) { error = "Invalid argument: " + ex.Message; }
        catch (InvalidOperationException ex) when (ex.Source is not null && ex.Source.StartsWith("ContextColony", StringComparison.Ordinal))
        {
            // Business-rule violations raised by our own services carry user-facing messages.
            error = ex.Message;
        }
        catch (Exception ex)
        {
            var reference = Guid.NewGuid().ToString("N")[..8];
            logger.LogError(ex, "MCP tool {Tool} failed (ref {Reference})", tool, reference);
            error = $"Internal error while running {tool} (ref {reference}). The error was logged on the ContextColony server; try again or use a different tool.";
        }
        sw.Stop();

        await RecordAsync(actor, tool, arguments, output, error, (int)sw.ElapsedMilliseconds);

        if (error is not null) throw new McpException(error);
        return output!.Markdown;
    }

    private async Task RecordAsync(ActorContext actor, string tool, object? arguments, ToolOutput? output, string? error, int durationMs)
    {
        // A fresh scope: if the tool failed half-way, its DbContext may hold unsaved garbage we must not flush.
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IColonyDbContext>();
            var args = arguments is null ? null : JsonSerializer.Serialize(arguments, ArgsJson);
            if (args is { Length: > MaxArgumentChars }) args = args[..MaxArgumentChars] + "…";
            var invocation = new ToolInvocation
            {
                WorkspaceId = actor.WorkspaceId,
                AgentId = actor.AgentId,
                UserId = actor.UserId,
                Channel = Channel,
                Tool = tool,
                Arguments = args,
                ResultCount = output?.ResultCount ?? 0,
                EstimatedTokens = output is null ? 0 : McpFormat.EstimateTokens(output.Markdown),
                DurationMs = durationMs,
                Success = error is null,
                Error = error is { Length: > 1000 } ? error[..1000] : error,
                ReturnedKnowledgeIds = output?.KnowledgeIds?.Distinct().ToList() ?? [],
            };
            db.ToolInvocations.Add(invocation);
            await db.SaveChangesAsync();

            if (output?.RetrievalQuery is { Length: > 0 } query)
            {
                var learning = scope.ServiceProvider.GetService<ILearningService>();
                if (learning is not null)
                    await learning.RecordRetrievalAsync(actor.WorkspaceId, query, invocation.ReturnedKnowledgeIds, output.BestScore);
            }

            await events.PublishAsync(actor.WorkspaceId, ColonyEvents.AgentActivity, new
            {
                invocation.Id,
                invocation.AgentId,
                AgentName = actor.Name,
                invocation.Channel,
                invocation.Tool,
                invocation.ResultCount,
                invocation.EstimatedTokens,
                invocation.DurationMs,
                invocation.Success,
                invocation.Error,
                invocation.CreatedAt,
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to record MCP tool invocation {Tool}", tool);
        }
    }
}
