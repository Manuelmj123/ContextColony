using ContextColony.Application.Abstractions;

namespace ContextColony.Mcp;

/// <summary>
/// Resolves "who is calling this MCP tool". The tool code is shared by two transports, which authenticate
/// differently:
/// <list type="bullet">
/// <item><b>Streamable HTTP</b> (Api): the agent API key arrives as <c>Authorization: Bearer cc_…</c> on every
/// request and is turned into claims by ASP.NET authentication; the accessor reads those claims.</item>
/// <item><b>stdio</b> (McpStdio): there is no HTTP request — the process is spawned by the agent with
/// <c>CONTEXTCOLONY_API_KEY</c> in its environment; the accessor validates that key against the agents table.</item>
/// </list>
/// Either way the result is an <see cref="ActorContext"/> bound to exactly one workspace, so workspace isolation and
/// repository allow-lists are enforced identically by the services.
/// </summary>
public interface IMcpActorAccessor
{
    /// <summary>Returns the current agent actor, or null when the caller is not (or no longer) authenticated.</summary>
    Task<ActorContext?> GetActorAsync(CancellationToken ct = default);
}
