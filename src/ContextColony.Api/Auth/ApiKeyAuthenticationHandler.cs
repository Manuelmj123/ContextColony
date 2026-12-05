using System.Security.Claims;
using System.Text.Encodings.Web;
using ContextColony.Application.Abstractions;
using ContextColony.Mcp.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ContextColony.Api.Auth;

/// <summary>
/// Authenticates <c>Authorization: Bearer cc_…</c> agent keys. The presented key is hashed (SHA-256) and looked up by
/// its indexed hash; revoked agents fail. <c>LastSeenAt</c> is refreshed at most once a minute so a chatty agent
/// doesn't turn every read into a write.
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private static readonly TimeSpan LastSeenThrottle = TimeSpan.FromMinutes(1);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var key = header["Bearer ".Length..].Trim();
        if (!ApiKeys.IsWellFormed(key)) return AuthenticateResult.Fail("Malformed API key.");

        var db = Context.RequestServices.GetRequiredService<IColonyDbContext>();
        var hash = ApiKeys.Hash(key);
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.ApiKeyHash == hash && !a.Revoked, Context.RequestAborted);
        if (agent is null) return AuthenticateResult.Fail("Unknown or revoked API key.");

        var now = DateTimeOffset.UtcNow;
        if (agent.LastSeenAt is null || now - agent.LastSeenAt > LastSeenThrottle)
        {
            var threshold = now - LastSeenThrottle;
            try
            {
                await db.Agents.Where(a => a.Id == agent.Id && (a.LastSeenAt == null || a.LastSeenAt < threshold))
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.LastSeenAt, now), Context.RequestAborted);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogDebug(ex, "Could not update LastSeenAt for agent {AgentId}", agent.Id);
            }
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, agent.Id.ToString()),
            new(ClaimTypes.Name, agent.Name),
            new(AuthConstants.KindClaim, AuthConstants.KindAgent),
            new(AuthConstants.WorkspaceClaim, agent.WorkspaceId.ToString()),
            new(AuthConstants.ScopesClaim, ((int)agent.Scopes).ToString()),
            new(AuthConstants.ReposClaim, string.Join(',', agent.RepositoryAllowList)),
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer realm=\"ContextColony\"";
        return Task.CompletedTask;
    }
}
