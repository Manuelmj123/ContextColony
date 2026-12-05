using Microsoft.AspNetCore.Mvc;
using ContextColony.Api.Auth;
using ContextColony.Api.Contracts;
using ContextColony.Api.Hosting;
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

/// <summary>Repository registration, sync/reindex, webhooks secrets, file/symbol browsing.</summary>
public static class RepositoryEndpoints
{
    public static string WebhookUrl(string publicUrl, Repository r) => r.Provider switch
    {
        RepositoryProvider.GitHub => $"{publicUrl}/api/webhooks/github/{r.Id}",
        RepositoryProvider.AzureDevOps => $"{publicUrl}/api/webhooks/azure-devops/{r.Id}",
        _ => $"{publicUrl}/api/webhooks/generic/{r.Id}",
    };

    public static void MapRepositoryEndpoints(this RouteGroupBuilder ws)
    {
        var repos = ws.MapGroup("/repositories");

        repos.MapGet("", async (HttpContext http, IColonyDbContext db, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var list = await db.Repositories.AsNoTracking().Where(r => r.WorkspaceId == actor.WorkspaceId).OrderBy(r => r.Name).ToListAsync(ct);
            return list.Where(r => actor.CanAccessRepository(r.Id)).Select(r => r.ToSummary()).ToList();
        }).AllowWorkspaceReaders();

        repos.MapPost("", async (CreateRepositoryRequest body, HttpContext http, IColonyDbContext db, ISecretProtector protector,
            [FromServices] IJobQueue jobs, IEventPublisher events, IAuditLogger audit, IConfiguration config, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var v = new Validator();
            var name = v.RepositoryName("name", body.Name);
            v.Enum("provider", body.Provider);
            var branch = v.Branch("branch", body.Branch);
            string source = "";
            if (body.Provider == RepositoryProvider.Local)
            {
                if (!LocalPathValidator.TryValidate(body.Source, LocalPathValidator.GetAllowedRoots(config), out source, out var error)) v.Error("source", error);
                if (!string.IsNullOrEmpty(body.Token) || body.CredentialId is not null) v.Error("token", "Local repositories do not use credentials.");
            }
            else source = v.RemoteUrl("source", body.Source);
            v.Policy("policy", body.Policy);
            if (body.Token is { Length: > 4096 }) v.Error("token", "Token is too long.");
            if (body.CredentialId is { } cid && !await IsUsableGitCredentialAsync(db, cid, actor.WorkspaceId, ct)) v.Error("credentialId", "Unknown git credential.");
            if (name.Length > 0 && await db.Repositories.AnyAsync(r => r.WorkspaceId == actor.WorkspaceId && r.Name == name, ct))
                v.Error("name", "A repository with this name already exists in the workspace.");
            if (!v.IsValid) return v.ToProblem();

            var repo = new Repository
            {
                WorkspaceId = actor.WorkspaceId, Name = name, Provider = body.Provider, Source = source, Branch = branch,
                Policy = body.Policy ?? new IndexingPolicy(), CredentialId = body.CredentialId,
            };
            if (!string.IsNullOrEmpty(body.Token)) repo.CredentialId = AddTokenCredential(db, protector, repo, body.Token);
            db.Repositories.Add(repo);
            await db.SaveChangesAsync(ct);

            await jobs.EnqueueAsync(actor.WorkspaceId, repo.Id, JobKind.FullIndex, JobTrigger.Registration, JobKeys.Index(repo.Id), ct: ct);
            await audit.LogAsync(actor, "repository.create", "repository", repo.Id.ToString(), new { name, provider = repo.Provider.ToString(), source, branch }, ct);
            await events.PublishAsync(actor.WorkspaceId, ColonyEvents.RepositoryUpdated, new { repositoryId = repo.Id, repo.Name, repo.Status, action = "created" }, ct);
            return Results.Created($"/api/workspaces/{actor.WorkspaceId}/repositories/{repo.Id}", repo.ToSummary());
        }).RequireWorkspaceRole(WorkspaceRole.Maintainer);

        repos.MapGet("/{id:guid}", async (Guid id, HttpContext http, IColonyDbContext db, [FromServices] IKnowledgeQueryService query, IConfiguration config, ILoggerFactory lf, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var repo = await FindAsync(db, actor, id, ct, tracking: false);
            if (repo is null) return NotFound();
            var recentJobs = await db.Jobs.Where(j => j.RepositoryId == id).OrderByDescending(j => j.CreatedAt).Take(10).ToDtosAsync(db, ct);
            IReadOnlyList<RelationshipDto> relationships = [];
            try { relationships = await query.GetRelationshipsAsync(actor, repo.Id.ToString(), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lf.CreateLogger("Repositories").LogWarning(ex, "Relationships unavailable for repository {RepositoryId}", id);
            }
            return Results.Ok(new RepositoryDetailDto(repo.ToSummary(), repo.Profile, repo.Policy, WebhookUrl(AppInfo.PublicUrl(config), repo),
                repo.WebhookSecretEncrypted is not null, recentJobs, relationships));
        }).AllowWorkspaceReaders();

        repos.MapPut("/{id:guid}", async (Guid id, UpdateRepositoryRequest body, HttpContext http, IColonyDbContext db, ISecretProtector protector,
            [FromServices] IJobQueue jobs, IEventPublisher events, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var repo = await FindAsync(db, actor, id, ct);
            if (repo is null) return NotFound();
            var v = new Validator();
            var branch = body.Branch is null ? repo.Branch : v.Branch("branch", body.Branch);
            v.Policy("policy", body.Policy);
            if (repo.Provider == RepositoryProvider.Local && (!string.IsNullOrEmpty(body.Token) || body.CredentialId is not null))
                v.Error("token", "Local repositories do not use credentials.");
            if (body.Token is { Length: > 4096 }) v.Error("token", "Token is too long.");
            if (body.CredentialId is { } cid && !await IsUsableGitCredentialAsync(db, cid, actor.WorkspaceId, ct)) v.Error("credentialId", "Unknown git credential.");
            if (!v.IsValid) return v.ToProblem();

            var branchChanged = !string.Equals(branch, repo.Branch, StringComparison.Ordinal);
            repo.Branch = branch;
            if (body.Policy is not null) repo.Policy = body.Policy;
            if (body.CredentialId is not null) repo.CredentialId = body.CredentialId;
            if (!string.IsNullOrEmpty(body.Token))
            {
                await db.Credentials.Where(c => c.Name == TokenCredentialName(repo.Id)).ExecuteDeleteAsync(ct);
                repo.CredentialId = AddTokenCredential(db, protector, repo, body.Token);
            }
            await db.SaveChangesAsync(ct);
            if (branchChanged)
                await jobs.EnqueueAsync(actor.WorkspaceId, repo.Id, JobKind.FullIndex, JobTrigger.Manual, JobKeys.Index(repo.Id), ct: ct);
            await audit.LogAsync(actor, "repository.update", "repository", repo.Id.ToString(),
                new { branch, policyChanged = body.Policy is not null, tokenChanged = !string.IsNullOrEmpty(body.Token), body.CredentialId }, ct);
            await events.PublishAsync(actor.WorkspaceId, ColonyEvents.RepositoryUpdated, new { repositoryId = repo.Id, repo.Name, repo.Status, action = "updated" }, ct);
            return Results.Ok(repo.ToSummary());
        }).RequireWorkspaceRole(WorkspaceRole.Maintainer);

        repos.MapDelete("/{id:guid}", async (Guid id, HttpContext http, IColonyDbContext db, [FromServices] IJobQueue jobs, IEventPublisher events, IAuditLogger audit, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var repo = await FindAsync(db, actor, id, ct);
            if (repo is null) return NotFound();

            // Stop pending work first so a running indexer doesn't recreate rows we are about to delete.
            var activeJobs = await db.Jobs.Where(j => j.RepositoryId == id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running))
                .Select(j => j.Id).ToListAsync(ct);
            foreach (var jobId in activeJobs) await jobs.CancelAsync(jobId, ct);

            // Graph: edges this repository produced, then nodes it owns (cascade removes edges touching them).
            await db.GraphEdges.Where(e => e.ProducedByRepositoryId == id).ExecuteDeleteAsync(ct);
            await db.GraphNodes.Where(n => n.RepositoryId == id).ExecuteDeleteAsync(ct);

            // Knowledge is not deleted (it may still be valuable history) but is no longer trusted.
            var now = DateTimeOffset.UtcNow;
            var entries = await db.KnowledgeEntries.Where(k => k.RepositoryId == id && k.Status != KnowledgeStatus.Outdated
                && k.Status != KnowledgeStatus.Rejected && k.Status != KnowledgeStatus.Merged && k.Status != KnowledgeStatus.Superseded).ToListAsync(ct);
            foreach (var k in entries)
            {
                k.Status = KnowledgeStatus.Outdated;
                k.Version += 1;
                k.UpdatedAt = now;
                db.KnowledgeRevisions.Add(new KnowledgeRevision
                {
                    KnowledgeEntryId = k.Id, Version = k.Version, Title = k.Title, Content = k.Content, Status = k.Status,
                    Verification = k.Verification, Confidence = k.Confidence, ChangedBy = actor.Name, ChangeReason = "repository removed",
                });
            }

            // Remove the repository from agent allow-lists.
            var agents = await db.Agents.Where(a => a.WorkspaceId == actor.WorkspaceId).ToListAsync(ct);
            foreach (var a in agents.Where(a => a.RepositoryAllowList.Contains(id))) a.RepositoryAllowList = a.RepositoryAllowList.Where(r => r != id).ToList();

            await db.Credentials.Where(c => c.Name == TokenCredentialName(id)).ExecuteDeleteAsync(ct);
            db.Repositories.Remove(repo); // cascades source files and symbols; knowledge.repository_id is set to NULL
            await db.SaveChangesAsync(ct);

            await audit.LogAsync(actor, "repository.delete", "repository", id.ToString(), new { repo.Name, knowledgeMarkedOutdated = entries.Count }, ct);
            await events.PublishAsync(actor.WorkspaceId, ColonyEvents.RepositoryUpdated, new { repositoryId = id, repo.Name, action = "deleted" }, ct);
            await events.PublishAsync(actor.WorkspaceId, ColonyEvents.StatsChanged, new { reason = "repository.delete" }, ct);
            return Results.NoContent();
        }).RequireWorkspaceRole(WorkspaceRole.Maintainer);

        repos.MapPost("/{id:guid}/sync", (Guid id, HttpContext http, IColonyDbContext db, [FromServices] IJobQueue jobs, IAuditLogger audit, CancellationToken ct) =>
            EnqueueAsync(id, JobKind.IncrementalIndex, http, db, jobs, audit, ct)).RequireWorkspaceRole(WorkspaceRole.Contributor);

        repos.MapPost("/{id:guid}/reindex", (Guid id, HttpContext http, IColonyDbContext db, [FromServices] IJobQueue jobs, IAuditLogger audit, CancellationToken ct) =>
            EnqueueAsync(id, JobKind.FullIndex, http, db, jobs, audit, ct)).RequireWorkspaceRole(WorkspaceRole.Contributor);

        repos.MapPost("/{id:guid}/webhook-secret", async (Guid id, HttpContext http, IColonyDbContext db, ISecretProtector protector, IAuditLogger audit, IConfiguration config, CancellationToken ct) =>
        {
            var actor = http.Actor();
            var repo = await FindAsync(db, actor, id, ct);
            if (repo is null) return NotFound();
            var secret = WebhookSignatures.GenerateSecret();
            repo.WebhookSecretEncrypted = protector.Protect(secret);
            await db.SaveChangesAsync(ct);
            await audit.LogAsync(actor, "repository.webhook_secret.rotate", "repository", id.ToString(), null, ct);
            return Results.Ok(new WebhookSecretDto(secret, WebhookUrl(AppInfo.PublicUrl(config), repo)));
        }).RequireWorkspaceRole(WorkspaceRole.Maintainer);

        repos.MapGet("/{id:guid}/files", async (Guid id, string? search, int? page, int? pageSize, HttpContext http, IColonyDbContext db, CancellationToken ct) =>
        {
            var actor = http.Actor();
            if (await FindAsync(db, actor, id, ct, tracking: false) is null) return NotFound();
            var (p, size) = Paging(page, pageSize);
            var q = db.SourceFiles.AsNoTracking().Where(f => f.RepositoryId == id && f.WorkspaceId == actor.WorkspaceId);
            if (!string.IsNullOrWhiteSpace(search)) q = q.Where(f => EF.Functions.ILike(f.Path, "%" + EscapeLike(search.Trim()) + "%"));
            var total = await q.CountAsync(ct);
            var items = await q.OrderBy(f => f.Path).Skip((p - 1) * size).Take(size)
                .Select(f => new SourceFileDto(f.Id, f.Path, f.Language, f.SizeBytes, f.LineCount, f.CommitSha, f.SecretsRedacted, f.IndexedAt)).ToListAsync(ct);
            return Results.Ok(new PagedResult<SourceFileDto>(items, total, p, size));
        }).AllowWorkspaceReaders();

        repos.MapGet("/{id:guid}/symbols", async (Guid id, string? search, string? kind, int? page, int? pageSize, HttpContext http, IColonyDbContext db, CancellationToken ct) =>
        {
            var actor = http.Actor();
            if (await FindAsync(db, actor, id, ct, tracking: false) is null) return NotFound();
            var (p, size) = Paging(page, pageSize);
            var q = db.CodeSymbols.AsNoTracking().Where(s => s.RepositoryId == id && s.WorkspaceId == actor.WorkspaceId);
            if (!string.IsNullOrWhiteSpace(kind))
            {
                if (!Enum.TryParse<SymbolKind>(kind, true, out var k)) return new Validator().Error("kind", $"Allowed: {string.Join(", ", Enum.GetNames<SymbolKind>())}.").ToProblem();
                q = q.Where(s => s.Kind == k);
            }
            if (!string.IsNullOrWhiteSpace(search))
            {
                var pattern = "%" + EscapeLike(search.Trim()) + "%";
                q = q.Where(s => EF.Functions.ILike(s.Name, pattern) || EF.Functions.ILike(s.FullyQualifiedName, pattern) || EF.Functions.ILike(s.FilePath, pattern));
            }
            var total = await q.CountAsync(ct);
            var items = await q.OrderBy(s => s.FilePath).ThenBy(s => s.StartLine).Skip((p - 1) * size).Take(size)
                .Select(s => new SymbolListItemDto(s.Id, s.Kind, s.Name, s.FullyQualifiedName, s.FilePath, s.StartLine, s.EndLine, s.Signature)).ToListAsync(ct);
            return Results.Ok(new PagedResult<SymbolListItemDto>(items, total, p, size));
        }).AllowWorkspaceReaders();

        repos.MapGet("/{id:guid}/context", async (Guid id, HttpContext http, [FromServices] IKnowledgeQueryService query, CancellationToken ct) =>
        {
            var ctx = await query.GetRepositoryContextAsync(http.Actor(), id.ToString(), ct);
            return ctx is null ? NotFound() : Results.Ok(ctx);
        }).AllowWorkspaceReaders();
    }

    private static async Task<IResult> EnqueueAsync(Guid id, JobKind kind, HttpContext http, IColonyDbContext db, [FromServices] IJobQueue jobs, IAuditLogger audit, CancellationToken ct)
    {
        var actor = http.Actor();
        var repo = await FindAsync(db, actor, id, ct, tracking: false);
        if (repo is null) return NotFound();
        // Idempotent: if a Queued/Running job already exists for this repository, the queue returns it.
        var job = await jobs.EnqueueAsync(actor.WorkspaceId, id, kind, JobTrigger.Manual, JobKeys.Index(id), ct: ct);
        await audit.LogAsync(actor, kind == JobKind.FullIndex ? "repository.reindex" : "repository.sync", "repository", id.ToString(), new { jobId = job.Id }, ct);
        return Results.Ok(job.ToDto(repo.Name));
    }

    public static string TokenCredentialName(Guid repositoryId) => $"repository:{repositoryId}:token";

    private static Guid AddTokenCredential(IColonyDbContext db, ISecretProtector protector, Repository repo, string token)
    {
        var credential = new Credential
        {
            WorkspaceId = repo.WorkspaceId, Name = TokenCredentialName(repo.Id), Kind = CredentialKind.GitToken,
            EncryptedValue = protector.Protect(token), Hint = Mapping.Hint(token),
        };
        db.Credentials.Add(credential);
        return credential.Id;
    }

    private static Task<bool> IsUsableGitCredentialAsync(IColonyDbContext db, Guid id, Guid workspaceId, CancellationToken ct) =>
        db.Credentials.AnyAsync(c => c.Id == id && c.Kind == CredentialKind.GitToken && (c.WorkspaceId == null || c.WorkspaceId == workspaceId), ct);

    internal static async Task<Repository?> FindAsync(IColonyDbContext db, ActorContext actor, Guid id, CancellationToken ct, bool tracking = true)
    {
        if (!actor.CanAccessRepository(id)) return null;
        var q = db.Repositories.Where(r => r.Id == id && r.WorkspaceId == actor.WorkspaceId);
        return await (tracking ? q : q.AsNoTracking()).FirstOrDefaultAsync(ct);
    }

    internal static (int Page, int PageSize) Paging(int? page, int? pageSize) => (Math.Max(1, page ?? 1), Math.Clamp(pageSize ?? 50, 1, 200));

    internal static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static IResult NotFound() => Results.Problem(title: "Repository not found", statusCode: StatusCodes.Status404NotFound);
}
