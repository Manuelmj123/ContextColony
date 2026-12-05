using ContextColony.Api.Auth;
using ContextColony.Application.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Api.Realtime;

/// <summary>
/// Real-time channel for the dashboard. Clients join one SignalR group per workspace (<c>ws:{id}</c>);
/// membership is verified on join, so events (job progress, agent activity…) never leak across workspaces.
/// Every connection is also in the <c>global</c> group for system-wide events.
/// </summary>
[Authorize]
public sealed class EventsHub(IColonyDbContext db) : Hub
{
    public const string GlobalGroup = "global";
    public static string WorkspaceGroup(Guid workspaceId) => $"ws:{workspaceId}";

    public override async Task OnConnectedAsync()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, GlobalGroup);
        await base.OnConnectedAsync();
    }

    public async Task JoinWorkspace(Guid workspaceId)
    {
        var user = Context.User;
        bool allowed;
        if (user is null) allowed = false;
        else if (user.IsAgent()) allowed = user.AgentActor()?.WorkspaceId == workspaceId;
        else if (user.IsUser() && user.PrincipalId() is { } userId)
            allowed = await db.WorkspaceMembers.AsNoTracking().AnyAsync(m => m.WorkspaceId == workspaceId && m.UserId == userId);
        else allowed = false;

        if (!allowed) throw new HubException("You are not a member of this workspace.");
        await Groups.AddToGroupAsync(Context.ConnectionId, WorkspaceGroup(workspaceId));
    }

    public Task LeaveWorkspace(Guid workspaceId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, WorkspaceGroup(workspaceId));
}
