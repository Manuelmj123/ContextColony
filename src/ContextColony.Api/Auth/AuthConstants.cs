using System.Security.Claims;
using ContextColony.Application.Abstractions;
using ContextColony.Domain.Enums;

namespace ContextColony.Api.Auth;

/// <summary>
/// Two kinds of callers, two authentication schemes:
/// <list type="bullet">
/// <item><b>Humans</b> (dashboard) use an HttpOnly cookie issued by <c>/api/auth/login</c>. Cookies are the safest
/// browser credential (not readable by JavaScript, so XSS can't steal them); SameSite=Lax blocks cross-site POSTs.</item>
/// <item><b>Agents</b> (Claude Code, Codex, scripts) send <c>Authorization: Bearer cc_…</c>. An agent key belongs to exactly one
/// workspace and carries scopes, so a leaked key can never reach other workspaces or exceed its permissions.</item>
/// </list>
/// A policy scheme picks the right handler per request so endpoints don't need to care.
/// </summary>
public static class AuthConstants
{
    public const string CookieScheme = "Cookies";
    public const string AgentKeyScheme = "AgentKey";
    public const string SmartScheme = "Colony";

    public const string UserPolicy = "User";
    public const string AgentPolicy = "Agent";

    public const string KindClaim = "cc:kind";       // "user" | "agent"
    public const string AdminClaim = "cc:admin";     // "true" for system admins (informational; admin checks hit the DB)
    public const string WorkspaceClaim = "cc:ws";    // agent's workspace
    public const string ScopesClaim = "cc:scopes";   // AgentScopes as int
    public const string ReposClaim = "cc:repos";     // comma-separated repository allow-list
    public const string KindUser = "user";
    public const string KindAgent = "agent";
}

public static class ClaimsPrincipalExtensions
{
    public static bool IsUser(this ClaimsPrincipal p) => p.Identity?.IsAuthenticated == true && p.FindFirstValue(AuthConstants.KindClaim) == AuthConstants.KindUser;
    public static bool IsAgent(this ClaimsPrincipal p) => p.Identity?.IsAuthenticated == true && p.FindFirstValue(AuthConstants.KindClaim) == AuthConstants.KindAgent;

    /// <summary>User id or agent id.</summary>
    public static Guid? PrincipalId(this ClaimsPrincipal p) => Guid.TryParse(p.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static string DisplayName(this ClaimsPrincipal p) => p.FindFirstValue(ClaimTypes.Email) ?? p.FindFirstValue(ClaimTypes.Name) ?? "unknown";

    /// <summary>Builds the agent actor from claims issued by <see cref="ApiKeyAuthenticationHandler"/>.</summary>
    public static ActorContext? AgentActor(this ClaimsPrincipal p)
    {
        if (!p.IsAgent() || p.PrincipalId() is not { } agentId || !Guid.TryParse(p.FindFirstValue(AuthConstants.WorkspaceClaim), out var ws)) return null;
        var scopes = int.TryParse(p.FindFirstValue(AuthConstants.ScopesClaim), out var s) ? (AgentScopes)s : AgentScopes.None;
        var repos = (p.FindFirstValue(AuthConstants.ReposClaim) ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(r => Guid.TryParse(r, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToArray();
        return new ActorContext(ActorType.Agent, p.FindFirstValue(ClaimTypes.Name) ?? "agent", ws, AgentId: agentId, Scopes: scopes,
            Role: WorkspaceRole.Viewer, AllowedRepositoryIds: repos.Length == 0 ? null : repos);
    }

    /// <summary>
    /// Actor for non-workspace operations (settings, credentials, users) — used for audit attribution only.
    /// <c>WorkspaceId = Guid.Empty</c> is stored as "no workspace" by the audit logger.
    /// </summary>
    public static ActorContext GlobalActor(this ClaimsPrincipal p, Guid? workspaceId = null) => p.IsAgent() && p.AgentActor() is { } a
        ? a
        : new ActorContext(ActorType.User, p.DisplayName(), workspaceId ?? Guid.Empty, UserId: p.PrincipalId(), Role: WorkspaceRole.Admin);
}
