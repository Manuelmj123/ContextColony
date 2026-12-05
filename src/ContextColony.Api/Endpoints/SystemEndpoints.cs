using Microsoft.AspNetCore.Mvc;
using ContextColony.Api.Auth;
using ContextColony.Api.Contracts;
using ContextColony.Api.Hosting;
using ContextColony.Api.Services;
using ContextColony.Api.Validation;
using ContextColony.Application.Abstractions;
using ContextColony.Application.AI;
using ContextColony.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Api.Endpoints;

/// <summary>System-wide information and admin-only settings (AI providers, encrypted credentials, users).</summary>
public static class SystemEndpoints
{
    public static void MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        // Any signed-in user: the dashboard needs the MCP URL to show connection instructions. Contains no secrets.
        app.MapGet("/api/system/info", (IConfiguration config) =>
        {
            var publicUrl = AppInfo.PublicUrl(config);
            return new SystemInfoDto(AppInfo.Version, publicUrl, publicUrl + "/mcp", config.GetValue("Workers:Enabled", true), AgentSetupSnippets.StdioCommand);
        }).RequireAuthorization(AuthConstants.UserPolicy);

        var settings = app.MapGroup("/api/settings/ai").RequireSystemAdmin();

        settings.MapGet("", async ([FromServices] IAiSettingsStore store, CancellationToken ct) => Results.Ok(await store.GetAsync(ct)));

        settings.MapPut("", async (AiSettings body, HttpContext http, [FromServices] IAiSettingsStore store, IColonyDbContext db, IAuditLogger audit, CancellationToken ct) =>
        {
            var v = new Validator();
            v.AiProvider("embedding", body.Embedding);
            v.AiProvider("summarization", body.Summarization);
            v.AiProvider("extraction", body.Extraction);
            v.AiProvider("rerank", body.Rerank);
            if (body.MonthlyBudgetUsd is < 0 or > 1_000_000) v.Error("monthlyBudgetUsd", "Must be between 0 and 1,000,000.");
            if (body.MaxConcurrency is < 1 or > 64) v.Error("maxConcurrency", "Must be between 1 and 64.");
            if (body.EmbeddingBatchSize is < 1 or > 2048) v.Error("embeddingBatchSize", "Must be between 1 and 2048.");
            var credentialIds = new[] { body.Embedding, body.Summarization, body.Extraction, body.Rerank }
                .Where(c => c?.CredentialId != null).Select(c => c!.CredentialId!.Value).Distinct().ToList();
            if (credentialIds.Count > 0)
            {
                var found = await db.Credentials.CountAsync(c => credentialIds.Contains(c.Id), ct);
                if (found != credentialIds.Count) v.Error("credentialId", "Unknown credential.");
            }
            if (!v.IsValid) return v.ToProblem();
            await store.SaveAsync(body, ct);
            await audit.LogAsync(http.User.GlobalActor(), "settings.ai.update", "settings", "ai",
                new { embedding = body.Embedding.Provider, summarization = body.Summarization.Provider, extraction = body.Extraction.Provider, rerank = body.Rerank.Provider, body.MonthlyBudgetUsd }, ct);
            return Results.Ok(await store.GetAsync(ct));
        });

        settings.MapPost("/test", async (AiTestRequest body, [FromServices] IAiUsageService usage, CancellationToken ct) =>
        {
            var v = new Validator();
            v.Enum("operation", body.Operation);
            v.AiProvider("config", body.Config);
            if (!v.IsValid) return v.ToProblem();
            var (ok, message) = await usage.TestAsync(body.Operation, body.Config!, ct);
            return Results.Ok(new AiTestResultDto(ok, message));
        });

        settings.MapGet("/usage", async (int? days, [FromServices] IAiUsageService usage, CancellationToken ct) =>
            Results.Ok(await usage.GetSummaryAsync(null, Math.Clamp(days ?? 30, 1, 365), ct)));

        var credentials = app.MapGroup("/api/credentials").RequireSystemAdmin();

        credentials.MapGet("", async (IColonyDbContext db, CancellationToken ct) =>
            (await db.Credentials.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct)).Select(c => c.ToDto()));

        // Secrets are encrypted with ASP.NET Data Protection (keys persisted in the DB) and never returned again — only a hint.
        credentials.MapPost("", async (CreateCredentialRequest body, HttpContext http, IColonyDbContext db, ISecretProtector protector, IAuditLogger audit, CancellationToken ct) =>
        {
            var v = new Validator();
            var name = v.Text("name", body.Name, 1, 200);
            v.Enum("kind", body.Kind);
            if (string.IsNullOrEmpty(body.Value)) v.Error("value", "Value is required.");
            else if (body.Value.Length > 8192) v.Error("value", "Value is too long.");
            if (body.WorkspaceId is { } wsId && !await db.Workspaces.AnyAsync(w => w.Id == wsId, ct)) v.Error("workspaceId", "Unknown workspace.");
            if (!v.IsValid) return v.ToProblem();
            var credential = new Credential
            {
                WorkspaceId = body.WorkspaceId, Name = name, Kind = body.Kind,
                EncryptedValue = protector.Protect(body.Value!), Hint = Mapping.Hint(body.Value!),
            };
            db.Credentials.Add(credential);
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(http.User.GlobalActor(body.WorkspaceId), "credential.create", "credential", credential.Id.ToString(), new { name, kind = body.Kind.ToString() }, ct);
            return Results.Created($"/api/credentials/{credential.Id}", credential.ToDto());
        });

        credentials.MapDelete("/{id:guid}", async (Guid id, HttpContext http, IColonyDbContext db, IAuditLogger audit, CancellationToken ct) =>
        {
            var credential = await db.Credentials.FirstOrDefaultAsync(c => c.Id == id, ct);
            if (credential is null) return Results.Problem(title: "Credential not found", statusCode: 404);
            db.Credentials.Remove(credential);
            await db.Repositories.Where(r => r.CredentialId == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.CredentialId, (Guid?)null), ct);
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(http.User.GlobalActor(credential.WorkspaceId), "credential.delete", "credential", id.ToString(), new { credential.Name }, ct);
            return Results.NoContent();
        });

        app.MapGet("/api/users", async (IColonyDbContext db, CancellationToken ct) =>
            await db.Users.AsNoTracking().OrderBy(u => u.Email)
                .Select(u => new UserDto(u.Id, u.Email, u.DisplayName, u.IsAdmin, u.CreatedAt, u.LastLoginAt)).ToListAsync(ct))
            .RequireSystemAdmin();
    }
}
