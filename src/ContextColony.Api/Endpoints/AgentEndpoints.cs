using ContextColony.Api.Auth;
using ContextColony.Api.Contracts;
using ContextColony.Api.Hosting;
using ContextColony.Api.Services;
using ContextColony.Api.Validation;
using ContextColony.Application.Abstractions;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Mcp.Security;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Api.Endpoints;

/// <summary>
/// Agent identities and their API keys. A key is shown exactly once at creation; only its SHA-256 hash is stored.
/// Revocation is immediate because every request re-validates the key against the database.
/// </summary>
public static class AgentEndpoints
{
    public static void MapAgentEndpoints(this RouteGroupBuilder ws)
    {
        var agents = ws.MapGroup("/agents");

        agents.MapGet("", async (HttpContext http, IColonyDbContext db, CancellationToken ct) =>
        {
            var wsId = http.Actor().WorkspaceId;
            var since = DateTimeOffset.UtcNow.AddDays(-7);
            var list = await db.Agents.AsNoTracking().Where(a => a.WorkspaceId == wsId).OrderBy(a => a.Revoked).ThenBy(a => a.Name).ToListAsync(ct);
            var invocations = await db.ToolInvocations.Where(t => t.WorkspaceId == wsId && t.AgentId != null && t.CreatedAt >= since)
                .GroupBy(t => t.AgentId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
            var contributions = await db.KnowledgeEntries.Where(k => k.WorkspaceId == wsId && k.CreatedByAgentId != null)
                .GroupBy(k => k.CreatedByAgentId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
            return list.Select(a => a.ToDto(invocations.GetValueOrDefault(a.Id), contributions.GetValueOrDefault(a.Id))).ToList();
        }).RequireWorkspaceRole(WorkspaceRole.Viewer);

        agents.MapPost("", async (CreateAgentRequest body, HttpContext http, IColonyDbContext db, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var v = new Validator();
            var name = v.Text("name", body.Name, 1, 100);
            v.Enum("kind", body.Kind);
            if (!Mapping.TryParseScopes(body.Scopes, out var scopes)) v.Error("scopes", "Allowed scopes: Read, Contribute, Review.");
            scopes |= AgentScopes.Read; // every agent can read; contribution/review are explicit opt-ins
            var allowList = await ValidateAllowListAsync(db, actor.WorkspaceId, body.RepositoryAllowList, v, ct);
            if (!v.IsValid) return v.ToProblem();

            var key = ApiKeys.Generate();
            var agent = new Agent
            {
                WorkspaceId = actor.WorkspaceId, Name = name, Kind = body.Kind, Scopes = scopes, RepositoryAllowList = allowList,
                ApiKeyHash = ApiKeys.Hash(key), KeyPrefix = ApiKeys.DisplayPrefix(key), CreatedByUserId = actor.UserId,
            };
            db.Agents.Add(agent);
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(actor, "agent.create", "agent", agent.Id.ToString(), new { name, kind = body.Kind.ToString(), scopes = Mapping.ScopeNames(scopes), allowList }, ct);
            return Results.Ok(new CreateAgentResponse(agent.ToDto(0, 0), key));
        }).RequireWorkspaceRole(WorkspaceRole.Maintainer);

        agents.MapPut("/{id:guid}", async (Guid id, UpdateAgentRequest body, HttpContext http, IColonyDbContext db, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id && a.WorkspaceId == actor.WorkspaceId, ct);
            if (agent is null) return Results.Problem(title: "Agent not found", statusCode: 404);
            var v = new Validator();
            var name = body.Name is null ? agent.Name : v.Text("name", body.Name, 1, 100);
            var scopes = agent.Scopes;
            if (body.Scopes is not null)
            {
                if (!Mapping.TryParseScopes(body.Scopes, out scopes)) v.Error("scopes", "Allowed scopes: Read, Contribute, Review.");
                scopes |= AgentScopes.Read;
            }
            var allowList = body.RepositoryAllowList is null ? agent.RepositoryAllowList : await ValidateAllowListAsync(db, actor.WorkspaceId, body.RepositoryAllowList, v, ct);
            if (!v.IsValid) return v.ToProblem();
            agent.Name = name;
            agent.Scopes = scopes;
            agent.RepositoryAllowList = allowList;
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(actor, "agent.update", "agent", id.ToString(), new { name, scopes = Mapping.ScopeNames(scopes), allowList }, ct);
            return Results.Ok(agent.ToDto(0, 0));
        }).RequireWorkspaceRole(WorkspaceRole.Maintainer);

        agents.MapDelete("/{id:guid}", async (Guid id, HttpContext http, IColonyDbContext db, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == id && a.WorkspaceId == actor.WorkspaceId, ct);
            if (agent is null) return Results.Problem(title: "Agent not found", statusCode: 404);
            agent.Revoked = true; // kept for attribution of past contributions/telemetry
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(actor, "agent.revoke", "agent", id.ToString(), new { agent.Name }, ct);
            return Results.NoContent();
        }).RequireWorkspaceRole(WorkspaceRole.Maintainer);

        agents.MapGet("/activity", async (Guid? agentId, int? limit, HttpContext http, IColonyDbContext db, CancellationToken ct) =>
        {
            var wsId = http.Actor().WorkspaceId;
            var q = db.ToolInvocations.AsNoTracking().Where(t => t.WorkspaceId == wsId);
            if (agentId is { } aid) q = q.Where(t => t.AgentId == aid);
            var rows = await q.OrderByDescending(t => t.CreatedAt).Take(Math.Clamp(limit ?? 100, 1, 1000)).ToListAsync(ct);
            var ids = rows.Where(r => r.AgentId != null).Select(r => r.AgentId!.Value).Distinct().ToList();
            var names = await db.Agents.AsNoTracking().Where(a => ids.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Name, ct);
            var userIds = rows.Where(r => r.AgentId == null && r.UserId != null).Select(r => r.UserId!.Value).Distinct().ToList();
            var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
            return rows.Select(r => new ToolInvocationDto(r.Id, r.AgentId,
                r.AgentId is { } a ? names.GetValueOrDefault(a) : r.UserId is { } u ? users.GetValueOrDefault(u) : null,
                r.Channel, r.Tool, r.Arguments, r.ResultCount, r.EstimatedTokens, r.DurationMs, r.Success, r.Error, r.CreatedAt)).ToList();
        }).RequireWorkspaceRole(WorkspaceRole.Viewer);

        agents.MapGet("/tool-usage", async (int? days, HttpContext http, IColonyDbContext db, CancellationToken ct) =>
        {
            var wsId = http.Actor().WorkspaceId;
            var since = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days ?? 7, 1, 365));
            var rows = await db.ToolInvocations.Where(t => t.WorkspaceId == wsId && t.CreatedAt >= since)
                .GroupBy(t => t.Tool)
                .Select(g => new { Tool = g.Key, Count = g.Count(), Duration = g.Average(t => (double)t.DurationMs), Tokens = g.Average(t => (double)t.EstimatedTokens) })
                .OrderByDescending(x => x.Count).ToListAsync(ct);
            return rows.Select(r => new ToolUsageDto(r.Tool, r.Count, Math.Round(r.Duration, 1), Math.Round(r.Tokens, 1))).ToList();
        }).RequireWorkspaceRole(WorkspaceRole.Viewer);

        agents.MapGet("/{id:guid}/setup", async (Guid id, HttpContext http, IColonyDbContext db, IConfiguration config, CancellationToken ct) =>
        {
            var wsId = http.Actor().WorkspaceId;
            if (!await db.Agents.AnyAsync(a => a.Id == id && a.WorkspaceId == wsId, ct)) return Results.Problem(title: "Agent not found", statusCode: 404);
            return Results.Ok(AgentSetupSnippets.Build(AppInfo.PublicUrl(config)));
        }).RequireWorkspaceRole(WorkspaceRole.Viewer);
    }

    private static async Task<List<Guid>> ValidateAllowListAsync(IColonyDbContext db, Guid workspaceId, IReadOnlyList<Guid>? ids, Validator v, CancellationToken ct)
    {
        var list = (ids ?? []).Distinct().ToList();
        if (list.Count == 0) return [];
        if (list.Count > 500) { v.Error("repositoryAllowList", "Too many repositories."); return []; }
        var found = await db.Repositories.CountAsync(r => r.WorkspaceId == workspaceId && list.Contains(r.Id), ct);
        if (found != list.Count) v.Error("repositoryAllowList", "Unknown repository in allow-list.");
        return list;
    }
}
