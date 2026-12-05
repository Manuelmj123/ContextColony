using Microsoft.AspNetCore.Mvc;
using System.Diagnostics;
using ContextColony.Api.Auth;
using ContextColony.Api.Contracts;
using ContextColony.Api.Services;
using ContextColony.Api.Validation;
using ContextColony.Application.Abstractions;
using ContextColony.Application.Contracts;
using ContextColony.Application.Indexing;
using ContextColony.Application.Knowledge;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Api.Endpoints;

/// <summary>Jobs, graph/impact, knowledge, learning, conflicts, gaps and the search playground.</summary>
public static class KnowledgeEndpoints
{
    public static void MapJobAndGraphEndpoints(this RouteGroupBuilder ws)
    {
        ws.MapGet("/jobs", async (string? status, Guid? repositoryId, int? limit, HttpContext http, IColonyDbContext db, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var q = db.Jobs.Where(j => j.WorkspaceId == actor.WorkspaceId);
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<JobStatus>(status, true, out var s)) return new Validator().Error("status", $"Allowed: {string.Join(", ", Enum.GetNames<JobStatus>())}.").ToProblem();
                q = q.Where(j => j.Status == s);
            }
            if (repositoryId is { } rid) q = q.Where(j => j.RepositoryId == rid);
            if (actor.AllowedRepositoryIds is { Count: > 0 } allowed) q = q.Where(j => j.RepositoryId == null || allowed.Contains(j.RepositoryId.Value));
            return Results.Ok(await q.OrderByDescending(j => j.CreatedAt).Take(Math.Clamp(limit ?? 50, 1, 500)).ToDtosAsync(db, ct));
        }).AllowWorkspaceReaders();

        ws.MapPost("/jobs/{id:guid}/cancel", async (Guid id, HttpContext http, IColonyDbContext db, [FromServices] IJobQueue jobs, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id && j.WorkspaceId == actor.WorkspaceId, ct);
            if (job is null) return Results.Problem(title: "Job not found", statusCode: 404);
            var cancelled = await jobs.CancelAsync(id, ct);
            if (!cancelled) return Results.Problem(title: "Job cannot be cancelled", detail: $"The job is {job.Status}.", statusCode: StatusCodes.Status409Conflict);
            await audit.LogAsync(actor, "job.cancel", "job", id.ToString(), new { kind = job.Kind.ToString() }, ct);
            var updated = await db.Jobs.AsNoTracking().FirstAsync(j => j.Id == id, ct);
            return Results.Ok(await updated.ToDtoAsync(db, ct));
        }).RequireWorkspaceRole(WorkspaceRole.Contributor);

        ws.MapGet("/graph", async (string? repositoryIds, string? kinds, string? search, bool? repositoryLevelOnly, HttpContext http, [FromServices] IKnowledgeQueryService query, CancellationToken ct) =>
        {
            var v = new Validator();
            var repoIds = ParseList(repositoryIds, s => Guid.TryParse(s, out var g) ? g : (Guid?)null, "repositoryIds", v);
            var nodeKinds = ParseList(kinds, s => Enum.TryParse<GraphNodeKind>(s, true, out var k) ? k : (GraphNodeKind?)null, "kinds", v);
            if (search is { Length: > 200 }) v.Error("search", "Too long.");
            if (!v.IsValid) return v.ToProblem();
            return Results.Ok(await query.GetGraphAsync(http.Actor(), new GraphQuery(repoIds, nodeKinds, string.IsNullOrWhiteSpace(search) ? null : search.Trim(), repositoryLevelOnly ?? false), ct));
        }).AllowWorkspaceReaders();

        ws.MapGet("/relationships", async (HttpContext http, [FromServices] IKnowledgeQueryService query, CancellationToken ct) =>
            Results.Ok(await query.GetRelationshipsAsync(http.Actor(), null, ct))).AllowWorkspaceReaders();

        ws.MapPost("/impact", async (ImpactRequest body, HttpContext http, [FromServices] IImpactAnalysisService impact, CancellationToken ct) =>
        {
            var v = new Validator();
            var target = v.Text("target", body.Target, 1, 500);
            v.OptionalText("changeDescription", body.ChangeDescription, 4000);
            v.OptionalText("repository", body.Repository, 200);
            if (!v.IsValid) return v.ToProblem();
            return Results.Ok(await impact.AnalyzeAsync(http.Actor(), body with { Target = target, MaxDepth = Math.Clamp(body.MaxDepth, 1, 5) }, ct));
        }).AllowWorkspaceReaders();
    }

    public static void MapKnowledgeEndpoints(this RouteGroupBuilder ws)
    {
        ws.MapGet("/knowledge", async (string? query, string? types, string? statuses, Guid? repositoryId, int? page, int? pageSize,
            HttpContext http, [FromServices] IKnowledgeQueryService knowledge, CancellationToken ct) =>
        {
            var v = new Validator();
            var t = ParseList(types, s => Enum.TryParse<KnowledgeType>(s, true, out var k) ? k : (KnowledgeType?)null, "types", v);
            var st = ParseList(statuses, s => Enum.TryParse<KnowledgeStatus>(s, true, out var k) ? k : (KnowledgeStatus?)null, "statuses", v);
            if (query is { Length: > 500 }) v.Error("query", "Too long.");
            if (!v.IsValid) return v.ToProblem();
            return Results.Ok(await knowledge.ListKnowledgeAsync(http.Actor(), string.IsNullOrWhiteSpace(query) ? null : query.Trim(), t, st, repositoryId,
                Math.Max(1, page ?? 1), Math.Clamp(pageSize ?? 25, 1, 200), ct));
        }).AllowWorkspaceReaders();

        ws.MapGet("/knowledge/{id:guid}", async (Guid id, HttpContext http, [FromServices] IKnowledgeQueryService knowledge, CancellationToken ct) =>
            await knowledge.GetKnowledgeDetailAsync(http.Actor(), id, ct) is { } detail
                ? Results.Ok(detail)
                : Results.Problem(title: "Knowledge entry not found", statusCode: 404)).AllowWorkspaceReaders();

        ws.MapPost("/knowledge", async (ProposeKnowledgeRequest body, HttpContext http, [FromServices] ILearningService learning, IAuditLogger audit, CancellationToken ct) =>
        {
            var v = new Validator();
            v.Enum("type", body.Type);
            v.Text("title", body.Title, 1, 300);
            v.Text("content", body.Content, 1, 50000);
            if (body.Confidence is < 0 or > 1) v.Error("confidence", "Must be between 0 and 1.");
            if (body.Tags is { Count: > 30 }) v.Error("tags", "At most 30 tags.");
            if (body.Evidence is { Count: > 30 }) v.Error("evidence", "At most 30 evidence items.");
            if (!v.IsValid) return v.ToProblem();
            var actor = http.Actor();
            var result = await learning.ProposeAsync(actor, body, ct);
            await audit.LogAsync(actor, "knowledge.propose", "knowledge", result.Id.ToString(), new { body.Type, body.Title, result.Status }, ct);
            return Results.Ok(result);
        }).RequireWorkspaceRole(WorkspaceRole.Contributor);

        ws.MapPut("/knowledge/{id:guid}", async (Guid id, EditKnowledgeRequest body, HttpContext http, [FromServices] ILearningService learning, IAuditLogger audit, CancellationToken ct) =>
        {
            var v = new Validator();
            v.Text("title", body.Title, 1, 300);
            v.Text("content", body.Content, 1, 50000);
            if (body.Type is { } t) v.Enum("type", t);
            v.OptionalText("reason", body.Reason, 2000);
            if (!v.IsValid) return v.ToProblem();
            var actor = http.Actor();
            var result = await learning.EditAsync(actor, id, body, ct);
            await audit.LogAsync(actor, "knowledge.edit", "knowledge", id.ToString(), new { body.Title, body.Reason }, ct);
            return Results.Ok(result);
        }).RequireWorkspaceRole(WorkspaceRole.Contributor);

        ws.MapPost("/knowledge/{id:guid}/review", async (Guid id, ReviewRequest body, HttpContext http, [FromServices] ILearningService learning, IAuditLogger audit, CancellationToken ct) =>
        {
            string[] actions = ["approve", "reject", "verify", "dispute", "invalidate", "restore"];
            if (!actions.Contains(body.Action?.Trim().ToLowerInvariant()))
                return new Validator().Error("action", $"Allowed: {string.Join(", ", actions)}.").ToProblem();
            var actor = http.Actor();
            var request = body with { Action = body.Action!.Trim().ToLowerInvariant(), Reason = body.Reason is { Length: > 2000 } r ? r[..2000] : body.Reason };
            var result = await learning.ReviewAsync(actor, id, request, ct);
            await audit.LogAsync(actor, "knowledge." + request.Action, "knowledge", id.ToString(), new { request.Reason }, ct);
            return Results.Ok(result);
        }).RequireWorkspaceRole(WorkspaceRole.Maintainer);

        ws.MapPost("/knowledge/{id:guid}/feedback", async (Guid id, KnowledgeFeedbackRequest body, HttpContext http, [FromServices] ILearningService learning, CancellationToken ct) =>
        {
            if (body.Comment is { Length: > 2000 }) return new Validator().Error("comment", "Too long.").ToProblem();
            await learning.RecordFeedbackAsync(http.Actor(), new FeedbackRequest(id, null, body.Helpful, body.Comment), ct);
            return Results.NoContent();
        }).RequireWorkspaceRole(WorkspaceRole.Viewer);

        // ---------- Learning ----------
        ws.MapGet("/learning/stats", async (int? days, HttpContext http, [FromServices] ILearningService learning, CancellationToken ct) =>
            Results.Ok(await learning.GetStatsAsync(http.Actor(), Math.Clamp(days ?? 30, 1, 365), ct))).AllowWorkspaceReaders();

        ws.MapGet("/learning/timeline", async (int? limit, HttpContext http, [FromServices] ILearningService learning, CancellationToken ct) =>
            Results.Ok(await learning.GetTimelineAsync(http.Actor(), Math.Clamp(limit ?? 100, 1, 1000), ct))).AllowWorkspaceReaders();

        ws.MapGet("/learning/review-queue", async (HttpContext http, [FromServices] IKnowledgeQueryService knowledge, CancellationToken ct) =>
        {
            var page = await knowledge.ListKnowledgeAsync(http.Actor(), null, null, [KnowledgeStatus.Proposed, KnowledgeStatus.NeedsReview], null, 1, 200, ct);
            return Results.Ok(page.Items);
        }).RequireWorkspaceRole(WorkspaceRole.Viewer);

        ws.MapPost("/learning/consolidate", async (HttpContext http, IColonyDbContext db, [FromServices] IJobQueue jobs, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var job = await jobs.EnqueueAsync(actor.WorkspaceId, null, JobKind.Consolidate, JobTrigger.Manual, JobKeys.Consolidate(actor.WorkspaceId), ct: ct);
            await audit.LogAsync(actor, "learning.consolidate", "job", job.Id.ToString(), null, ct);
            return Results.Ok(job.ToDto(null));
        }).RequireWorkspaceRole(WorkspaceRole.Maintainer);

        // ---------- Conflicts & gaps ----------
        ws.MapGet("/conflicts", async (string? status, HttpContext http, [FromServices] ILearningService learning, CancellationToken ct) =>
        {
            ConflictStatus? s = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<ConflictStatus>(status, true, out var parsed)) return new Validator().Error("status", $"Allowed: {string.Join(", ", Enum.GetNames<ConflictStatus>())}.").ToProblem();
                s = parsed;
            }
            return Results.Ok(await learning.ListConflictsAsync(http.Actor(), s, ct));
        }).AllowWorkspaceReaders();

        ws.MapPost("/conflicts", async (ConflictReportRequest body, HttpContext http, [FromServices] ILearningService learning, IAuditLogger audit, CancellationToken ct) =>
        {
            var v = new Validator();
            v.Enum("kind", body.Kind);
            v.Text("description", body.Description, 1, 4000);
            if (!v.IsValid) return v.ToProblem();
            var actor = http.Actor();
            var conflict = await learning.ReportConflictAsync(actor, body, ct);
            await audit.LogAsync(actor, "conflict.report", "conflict", conflict.Id.ToString(), new { body.KnowledgeEntryId, body.Kind }, ct);
            return Results.Ok(conflict);
        }).RequireWorkspaceRole(WorkspaceRole.Contributor);

        ws.MapPost("/conflicts/{id:guid}/resolve", async (Guid id, ResolveConflictRequest body, HttpContext http, [FromServices] ILearningService learning, IAuditLogger audit, CancellationToken ct) =>
        {
            string[] actions = ["keep-both", "keep-entry", "keep-other", "merge", "dismiss"];
            var v = new Validator();
            if (!actions.Contains(body.Action?.Trim().ToLowerInvariant())) v.Error("action", $"Allowed: {string.Join(", ", actions)}.");
            v.Text("resolution", body.Resolution, 1, 4000);
            if (!v.IsValid) return v.ToProblem();
            var actor = http.Actor();
            var conflict = await learning.ResolveConflictAsync(actor, id, body with { Action = body.Action!.Trim().ToLowerInvariant() }, ct);
            await audit.LogAsync(actor, "conflict.resolve", "conflict", id.ToString(), new { body.Action, body.Resolution }, ct);
            return Results.Ok(conflict);
        }).RequireWorkspaceRole(WorkspaceRole.Maintainer);

        ws.MapGet("/gaps", async (HttpContext http, [FromServices] ILearningService learning, CancellationToken ct) =>
            Results.Ok(await learning.ListGapsAsync(http.Actor(), ct))).AllowWorkspaceReaders();
    }

    /// <summary>Playground: the same retrieval agents get through MCP, recorded as channel "playground".</summary>
    public static void MapSearchEndpoints(this RouteGroupBuilder ws)
    {
        ws.MapPost("/search/code", async (CodeSearchBody body, HttpContext http, [FromServices] IRetrievalService retrieval, IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            var v = new Validator();
            var query = v.Text("query", body.Query, 1, 500);
            if (!v.IsValid) return v.ToProblem();
            var actor = http.Actor();
            var sw = Stopwatch.StartNew();
            var hits = await retrieval.SearchCodeAsync(new SearchScope(actor.WorkspaceId, actor.AllowedRepositoryIds, body.RepositoryIds is { Count: > 0 } r ? r : null),
                new CodeSearchRequest(query, Math.Clamp(body.Limit ?? 10, 1, 100), body.Kinds is { Count: > 0 } k ? k : null, body.Languages is { Count: > 0 } l ? l : null), ct);
            await RecordAsync(scopes, actor, "search_code", body, hits.Count, hits.Sum(h => h.Snippet.Length) / 4, sw, [], ct);
            return Results.Ok(hits);
        }).AllowWorkspaceReaders();

        ws.MapPost("/search/knowledge", async (KnowledgeSearchBody body, HttpContext http, [FromServices] IRetrievalService retrieval, IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            var v = new Validator();
            var query = v.Text("query", body.Query, 1, 500);
            if (!v.IsValid) return v.ToProblem();
            var actor = http.Actor();
            var sw = Stopwatch.StartNew();
            var hits = await retrieval.SearchKnowledgeAsync(new SearchScope(actor.WorkspaceId, actor.AllowedRepositoryIds),
                new KnowledgeSearchRequest(query, Math.Clamp(body.Limit ?? 10, 1, 100), body.Types is { Count: > 0 } t ? t : null,
                    IncludeProposed: body.IncludeProposed ?? false, IncludeOutdated: body.IncludeOutdated ?? false), ct);
            await RecordAsync(scopes, actor, "search_knowledge", body, hits.Count, hits.Sum(h => h.Knowledge.Content.Length) / 4, sw, hits.Select(h => h.Knowledge.Id).ToList(), ct);
            return Results.Ok(hits);
        }).AllowWorkspaceReaders();

        ws.MapPost("/task-context", async (TaskContextRequest body, HttpContext http, [FromServices] ITaskContextService taskContext, IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            var v = new Validator();
            var task = v.Text("task", body.Task, 1, 4000);
            if (body.MaxTokens is < 500 or > 64000) v.Error("maxTokens", "Must be between 500 and 64000.");
            if (!v.IsValid) return v.ToProblem();
            var actor = http.Actor();
            var sw = Stopwatch.StartNew();
            var result = await taskContext.GetTaskContextAsync(actor, body with { Task = task }, ct);
            var ids = result.Knowledge.Concat(result.Conventions).Concat(result.PriorSolutions).Concat(result.Decisions).Concat(result.KnownIssues)
                .Select(k => k.Knowledge.Id).Distinct().ToList();
            await RecordAsync(scopes, actor, "get_task_context", body, result.RelevantCode.Count + ids.Count, result.EstimatedTokens, sw, ids, ct);
            return Results.Ok(result);
        }).AllowWorkspaceReaders();
    }

    private static async Task RecordAsync(IServiceScopeFactory scopes, ActorContext actor, string tool, object args, int count, int tokens, Stopwatch sw, List<Guid> knowledgeIds, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IColonyDbContext>();
        var json = System.Text.Json.JsonSerializer.Serialize(args, System.Text.Json.JsonSerializerOptions.Web);
        db.ToolInvocations.Add(new ToolInvocation
        {
            WorkspaceId = actor.WorkspaceId, AgentId = actor.AgentId, UserId = actor.UserId,
            Channel = actor.Type == ActorType.Agent ? "rest" : "playground", Tool = tool,
            Arguments = json.Length > 2000 ? json[..2000] : json, ResultCount = count, EstimatedTokens = tokens,
            DurationMs = (int)sw.ElapsedMilliseconds, ReturnedKnowledgeIds = knowledgeIds,
        });
        await db.SaveChangesAsync(ct);
    }

    internal static IReadOnlyList<T>? ParseList<T>(string? csv, Func<string, T?> parse, string field, Validator v) where T : struct
    {
        if (string.IsNullOrWhiteSpace(csv)) return null;
        var result = new List<T>();
        foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (parse(part) is { } value) result.Add(value);
            else v.Error(field, $"Invalid value '{part}'.");
        }
        return result.Count == 0 ? null : result;
    }
}
