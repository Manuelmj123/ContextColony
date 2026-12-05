using ContextColony.Application.Abstractions;
using ContextColony.Mcp;
using ContextColony.Mcp.Security;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.McpStdio;

public sealed record StdioApiKey(string Value);

/// <summary>
/// stdio has no HTTP request to authenticate, so the key from <c>CONTEXTCOLONY_API_KEY</c> is validated against the
/// agents table on every tool call (cheap indexed lookup). Re-checking each time means revoking the agent in the
/// dashboard cuts off an already-running stdio session too.
/// </summary>
public sealed class StdioMcpActorAccessor(StdioApiKey key, IColonyDbContext db) : IMcpActorAccessor
{
    public const string ApiKeyVariable = "CONTEXTCOLONY_API_KEY";

    public async Task<ActorContext?> GetActorAsync(CancellationToken ct = default)
    {
        var hash = ApiKeys.Hash(key.Value);
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.ApiKeyHash == hash && !a.Revoked, ct);
        if (agent is null) return null;
        if (agent.LastSeenAt is null || DateTimeOffset.UtcNow - agent.LastSeenAt > TimeSpan.FromMinutes(1))
        {
            var now = DateTimeOffset.UtcNow;
            await db.Agents.Where(a => a.Id == agent.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.LastSeenAt, now), ct);
        }
        return AgentActors.From(agent);
    }
}
