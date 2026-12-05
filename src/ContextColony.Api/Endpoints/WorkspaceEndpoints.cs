using Microsoft.AspNetCore.Mvc;
using ContextColony.Api.Auth;
using ContextColony.Api.Contracts;
using ContextColony.Api.Services;
using ContextColony.Api.Validation;
using ContextColony.Application.Abstractions;
using ContextColony.Application.Knowledge;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Api.Endpoints;

/// <summary>Workspaces, members, audit log and overview statistics.</summary>
public static class WorkspaceEndpoints
{
    public static void MapWorkspaceEndpoints(this IEndpointRouteBuilder app, RouteGroupBuilder ws)
    {
        var root = app.MapGroup("/api/workspaces").RequireAuthorization(AuthConstants.UserPolicy);

        // Only workspaces the user is a member of are ever listed.
        root.MapGet("", async (HttpContext http, IColonyDbContext db, CancellationToken ct) =>
        {
            var userId = http.User.PrincipalId()!.Value;
            return await db.WorkspaceMembers.AsNoTracking().Where(m => m.UserId == userId).OrderBy(m => m.Workspace!.Name)
                .Select(m => new WorkspaceDto(m.WorkspaceId, m.Workspace!.Name, m.Workspace.Slug, m.Workspace.Description, m.Role, m.Workspace.Settings, m.Workspace.CreatedAt))
                .ToListAsync(ct);
        });

        root.MapPost("", async (CreateWorkspaceRequest body, HttpContext http, IColonyDbContext db, AccountService accounts, IAuditLogger audit, CancellationToken ct) =>
        {
            var v = new Validator();
            var name = v.Text("name", body.Name, 1, 200);
            var description = v.OptionalText("description", body.Description, 2000);
            if (!v.IsValid) return v.ToProblem();
            var userId = http.User.PrincipalId()!.Value;
            var workspace = await accounts.NewWorkspaceAsync(name, description, userId, ct);
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(new ActorContext(ActorType.User, http.User.DisplayName(), workspace.Id, UserId: userId, Role: WorkspaceRole.Admin),
                "workspace.create", "workspace", workspace.Id.ToString(), new { name }, ct);
            return Results.Created($"/api/workspaces/{workspace.Id}",
                new WorkspaceDto(workspace.Id, workspace.Name, workspace.Slug, workspace.Description, WorkspaceRole.Admin, workspace.Settings, workspace.CreatedAt));
        });

        ws.MapPut("", async (UpdateWorkspaceRequest body, HttpContext http, IColonyDbContext db, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var v = new Validator();
            var name = v.Text("name", body.Name, 1, 200);
            var description = v.OptionalText("description", body.Description, 2000);
            v.WorkspaceSettings("settings", body.Settings);
            if (!v.IsValid) return v.ToProblem();
            var workspace = await db.Workspaces.FirstAsync(w => w.Id == actor.WorkspaceId, ct);
            workspace.Name = name;
            workspace.Description = description;
            if (body.Settings is not null) workspace.Settings = body.Settings;
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(actor, "workspace.update", "workspace", workspace.Id.ToString(), new { name, body.Settings }, ct);
            return Results.Ok(new WorkspaceDto(workspace.Id, workspace.Name, workspace.Slug, workspace.Description, actor.Role, workspace.Settings, workspace.CreatedAt));
        }).RequireWorkspaceRole(WorkspaceRole.Admin);

        ws.MapDelete("", async (HttpContext http, IColonyDbContext db, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var id = actor.WorkspaceId;
            // Tables without a FK to workspaces are cleaned explicitly; the rest cascades from the workspace row.
            await db.Jobs.Where(j => j.WorkspaceId == id).ExecuteDeleteAsync(ct);
            await db.ToolInvocations.Where(t => t.WorkspaceId == id).ExecuteDeleteAsync(ct);
            await db.KnowledgeFeedback.Where(f => f.WorkspaceId == id).ExecuteDeleteAsync(ct);
            await db.KnowledgeGaps.Where(g => g.WorkspaceId == id).ExecuteDeleteAsync(ct);
            await db.Credentials.Where(c => c.WorkspaceId == id).ExecuteDeleteAsync(ct);
            await db.Workspaces.Where(w => w.Id == id).ExecuteDeleteAsync(ct);
            await audit.LogAsync(actor, "workspace.delete", "workspace", id.ToString(), null, ct);
            return Results.NoContent();
        }).RequireWorkspaceRole(WorkspaceRole.Admin);

        // ---------- Members ----------
        ws.MapGet("/members", async (HttpContext http, IColonyDbContext db, CancellationToken ct) =>
        {
            var wsId = http.Actor().WorkspaceId;
            return await db.WorkspaceMembers.AsNoTracking().Where(m => m.WorkspaceId == wsId).OrderBy(m => m.User!.Email)
                .Select(m => new MemberDto(m.UserId, m.User!.Email, m.User.DisplayName, m.Role)).ToListAsync(ct);
        }).RequireWorkspaceRole(WorkspaceRole.Viewer);

        ws.MapPost("/members", async (AddMemberRequest body, HttpContext http, IColonyDbContext db, AccountService accounts, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var v = new Validator();
            var email = v.Email("email", body.Email);
            v.Enum("role", body.Role);
            if (!v.IsValid) return v.ToProblem();

            var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
            var created = false;
            if (user is null)
            {
                var displayName = v.Text("displayName", string.IsNullOrWhiteSpace(body.DisplayName) ? email.Split('@')[0] : body.DisplayName, 1, 100);
                var password = v.Password("password", body.Password);
                if (!v.IsValid) return v.ToProblem();
                user = accounts.NewUser(email, displayName, password, isAdmin: false);
                db.Users.Add(user);
                created = true;
            }
            else if (await db.WorkspaceMembers.AnyAsync(m => m.WorkspaceId == actor.WorkspaceId && m.UserId == user.Id, ct))
            {
                return Results.Problem(title: "Already a member", statusCode: StatusCodes.Status409Conflict);
            }
            db.WorkspaceMembers.Add(new WorkspaceMember { WorkspaceId = actor.WorkspaceId, UserId = user.Id, Role = body.Role });
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(actor, "member.add", "user", user.Id.ToString(), new { email, role = body.Role.ToString(), created }, ct);
            return Results.Ok(new MemberDto(user.Id, user.Email, user.DisplayName, body.Role));
        }).RequireWorkspaceRole(WorkspaceRole.Admin);

        ws.MapPut("/members/{userId:guid}", async (Guid userId, UpdateMemberRequest body, HttpContext http, IColonyDbContext db, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var v = new Validator();
            v.Enum("role", body.Role);
            if (!v.IsValid) return v.ToProblem();
            var member = await db.WorkspaceMembers.Include(m => m.User).FirstOrDefaultAsync(m => m.WorkspaceId == actor.WorkspaceId && m.UserId == userId, ct);
            if (member is null) return Results.Problem(title: "Member not found", statusCode: 404);
            if (member.Role == WorkspaceRole.Admin && body.Role != WorkspaceRole.Admin && await IsLastAdminAsync(db, actor.WorkspaceId, ct))
                return Results.Problem(title: "Cannot demote the last admin", statusCode: StatusCodes.Status409Conflict);
            var previous = member.Role;
            member.Role = body.Role;
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(actor, "member.update", "user", userId.ToString(), new { from = previous.ToString(), to = body.Role.ToString() }, ct);
            return Results.Ok(new MemberDto(member.UserId, member.User!.Email, member.User.DisplayName, member.Role));
        }).RequireWorkspaceRole(WorkspaceRole.Admin);

        ws.MapDelete("/members/{userId:guid}", async (Guid userId, HttpContext http, IColonyDbContext db, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var member = await db.WorkspaceMembers.FirstOrDefaultAsync(m => m.WorkspaceId == actor.WorkspaceId && m.UserId == userId, ct);
            if (member is null) return Results.Problem(title: "Member not found", statusCode: 404);
            if (member.Role == WorkspaceRole.Admin && await IsLastAdminAsync(db, actor.WorkspaceId, ct))
                return Results.Problem(title: "Cannot remove the last admin", statusCode: StatusCodes.Status409Conflict);
            db.WorkspaceMembers.Remove(member);
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(actor, "member.remove", "user", userId.ToString(), null, ct);
            return Results.NoContent();
        }).RequireWorkspaceRole(WorkspaceRole.Admin);

        // ---------- Audit ----------
        ws.MapGet("/audit", async (int? limit, HttpContext http, IColonyDbContext db, CancellationToken ct) =>
        {
            var wsId = http.Actor().WorkspaceId;
            var rows = await db.AuditLogs.AsNoTracking().Where(a => a.WorkspaceId == wsId).OrderByDescending(a => a.CreatedAt)
                .Take(Math.Clamp(limit ?? 100, 1, 1000)).ToListAsync(ct);
            return rows.Select(a => new AuditLogDto(a.Id, a.ActorType, a.Actor, a.Action, a.TargetType, a.TargetId, Mapping.ParseJson(a.Details), a.CreatedAt));
        }).RequireWorkspaceRole(WorkspaceRole.Maintainer);

        // ---------- Overview ----------
        ws.MapGet("/stats", async (HttpContext http, StatsService stats, CancellationToken ct) => Results.Ok(await stats.GetAsync(http.Actor(), ct)))
            .AllowWorkspaceReaders();

        ws.MapGet("/overview", async (HttpContext http, [FromServices] IKnowledgeQueryService query, CancellationToken ct) =>
            Results.Ok(await query.GetSystemOverviewAsync(http.Actor(), ct))).AllowWorkspaceReaders();
    }

    private static async Task<bool> IsLastAdminAsync(IColonyDbContext db, Guid workspaceId, CancellationToken ct) =>
        await db.WorkspaceMembers.CountAsync(m => m.WorkspaceId == workspaceId && m.Role == WorkspaceRole.Admin, ct) <= 1;
}
