using ContextColony.Api.Auth;
using ContextColony.Application.Abstractions;
using ContextColony.Mcp;

namespace ContextColony.Api.Mcp;

/// <summary>
/// MCP over Streamable HTTP: the agent key was already validated by <see cref="ApiKeyAuthenticationHandler"/> for
/// this HTTP request (the <c>/mcp</c> endpoint requires the Agent policy), so the actor is just read from claims.
/// Works because the server runs stateless — every tool call is a normal HTTP request with its own HttpContext.
/// </summary>
public sealed class HttpMcpActorAccessor(IHttpContextAccessor accessor) : IMcpActorAccessor
{
    public Task<ActorContext?> GetActorAsync(CancellationToken ct = default) =>
        Task.FromResult(accessor.HttpContext?.User.AgentActor());
}
