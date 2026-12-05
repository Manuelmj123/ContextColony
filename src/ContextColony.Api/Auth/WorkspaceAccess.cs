using ContextColony.Application.Abstractions;
using ContextColony.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Api.Auth;

/// <summary>Endpoint metadata: minimum workspace role, and whether read-only agent keys may call the route.</summary>
public sealed record WorkspaceRoleRequirement(WorkspaceRole MinRole, bool AllowAgents);

/// <summary>
/// Workspace isolation for every <c>/api/workspaces/{ws}/…</c> route. Runs before each handler and:
/// <list type="number">
/// <item>requires an authenticated caller (401 otherwise);</item>
/// <item>for users: requires a <c>workspace_members</c> row for this workspace (403 otherwise — even for system admins,
/// so one team's code and knowledge are never visible to another) with at least the route's role
/// (Viewer &lt; Contributor &lt; Maintainer &lt; Admin);</item>
/// <item>for agent keys: the key's workspace must equal <c>{ws}</c> and the route must be marked agent-readable;</item>
/// <item>stores the resulting <see cref="ActorContext"/> in <c>HttpContext.Items</c> for the handler.</item>
/// </list>
/// Routes without explicit metadata default to Admin — secure by default if someone forgets to annotate.
/// </summary>
public sealed class WorkspaceAccessFilter : IEndpointFilter
{
    public const string ActorItemKey = "cc:actor";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!Guid.TryParse(http.GetRouteValue("ws")?.ToString(), out var workspaceId))
            return Results.Problem(title: "Workspace not found", statusCode: StatusCodes.Status404NotFound);

        var user = http.User;
        if (user.Identity?.IsAuthenticated != true)
            return Results.Problem(title: "Authentication required", statusCode: StatusCodes.Status401Unauthorized);

        var requirement = http.GetEndpoint()?.Metadata.GetMetadata<WorkspaceRoleRequirement>() ?? new WorkspaceRoleRequirement(WorkspaceRole.Admin, false);
        ActorContext actor;

        if (user.IsAgent())
        {
            var agent = user.AgentActor();
            if (agent is null || agent.WorkspaceId != workspaceId)
                return Results.Problem(title: "Forbidden", detail: "This API key belongs to a different workspace.", statusCode: StatusCodes.Status403Forbidden);
            if (!requirement.AllowAgents || !agent.CanRead)
                return Results.Problem(title: "Forbidden", detail: "Agent API keys may only call read-only routes. Use the MCP endpoint for contributions.", statusCode: StatusCodes.Status403Forbidden);
            actor = agent;
        }
        else if (user.IsUser() && user.PrincipalId() is { } userId)
        {
            var db = http.RequestServices.GetRequiredService<IColonyDbContext>();
            var membership = await db.WorkspaceMembers.AsNoTracking()
                .Where(m => m.WorkspaceId == workspaceId && m.UserId == userId)
                .Select(m => new { m.Role, m.User!.Email })
                .FirstOrDefaultAsync(http.RequestAborted);
            if (membership is null)
                return Results.Problem(title: "Forbidden", detail: "You are not a member of this workspace.", statusCode: StatusCodes.Status403Forbidden);
            if (membership.Role < requirement.MinRole)
                return Results.Problem(title: "Forbidden", detail: $"This action requires the {requirement.MinRole} role (you are {membership.Role}).", statusCode: StatusCodes.Status403Forbidden);
            actor = new ActorContext(ActorType.User, membership.Email, workspaceId, UserId: userId, Scopes: AgentScopes.Read, Role: membership.Role);
        }
        else
        {
            return Results.Problem(title: "Authentication required", statusCode: StatusCodes.Status401Unauthorized);
        }

        http.Items[ActorItemKey] = actor;
        return await next(context);
    }
}

/// <summary>Allows only system administrators (checked against the database, so demotion takes effect immediately).</summary>
public sealed class SystemAdminFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!http.User.IsUser() || http.User.PrincipalId() is not { } userId)
            return Results.Problem(title: "Authentication required", statusCode: StatusCodes.Status401Unauthorized);
        var db = http.RequestServices.GetRequiredService<IColonyDbContext>();
        var isAdmin = await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.IsAdmin, http.RequestAborted);
        if (!isAdmin) return Results.Problem(title: "Forbidden", detail: "System administrator role required.", statusCode: StatusCodes.Status403Forbidden);
        return await next(context);
    }
}

public static class WorkspaceAccessExtensions
{
    /// <summary>The actor resolved by <see cref="WorkspaceAccessFilter"/> for this request.</summary>
    public static ActorContext Actor(this HttpContext http) =>
        http.Items[WorkspaceAccessFilter.ActorItemKey] as ActorContext
        ?? throw new InvalidOperationException("No workspace actor: endpoint is missing the WorkspaceAccessFilter.");

    public static TBuilder RequireWorkspaceRole<TBuilder>(this TBuilder builder, WorkspaceRole role, bool allowAgents = false)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(new WorkspaceRoleRequirement(role, allowAgents));

    /// <summary>Viewer role; also callable with a read-scoped agent key of the same workspace.</summary>
    public static TBuilder AllowWorkspaceReaders<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
        => builder.RequireWorkspaceRole(WorkspaceRole.Viewer, allowAgents: true);

    public static TBuilder RequireSystemAdmin<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        builder.RequireAuthorization(AuthConstants.UserPolicy);
        builder.AddEndpointFilter(new SystemAdminFilter());
        return builder;
    }
}
