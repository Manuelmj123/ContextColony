using System.Text.Json;
using ContextColony.Api.Hosting;
using ContextColony.Api.Validation;
using ContextColony.Application.Abstractions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Api.Endpoints;

/// <summary>
/// Push notifications from git hosts → incremental re-index. These routes are anonymous (git hosts can't log in);
/// authenticity comes from the per-repository secret (HMAC signature for GitHub, shared secret otherwise).
/// Handlers are defensive: a malformed payload yields 400, a bad secret 401, never a 500.
/// </summary>
public static class WebhookEndpoints
{
    private const int MaxBodyBytes = 5 * 1024 * 1024;

    public static void MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        var hooks = app.MapGroup("/api/webhooks").AllowAnonymous().RequireRateLimiting(RateLimitPolicies.Webhook);

        hooks.MapPost("/github/{repositoryId:guid}", async (Guid repositoryId, HttpContext http, CancellationToken ct) =>
        {
            var (repo, secret, body, error) = await LoadAsync(http, repositoryId, ct);
            if (error is not null) return error;
            if (!WebhookSignatures.VerifyGitHub(secret!, body, http.Request.Headers["X-Hub-Signature-256"]))
                return Results.Problem(title: "Invalid signature", statusCode: StatusCodes.Status401Unauthorized);

            var evt = http.Request.Headers["X-GitHub-Event"].ToString();
            if (evt == "ping") return Results.Ok(new { ok = true, message = "pong" });
            if (!TryParse(body, out var json)) return BadPayload();
            using (json)
            {
                var root = json!.RootElement;
                var branchRef = "refs/heads/" + repo!.Branch;
                var relevant = evt switch
                {
                    "push" => Str(root, "ref") == branchRef,
                    "pull_request" => Str(root, "action") == "closed"
                                      && root.TryGetProperty("pull_request", out var pr) && pr.ValueKind == JsonValueKind.Object
                                      && pr.TryGetProperty("merged", out var merged) && merged.ValueKind == JsonValueKind.True
                                      && pr.TryGetProperty("base", out var b) && b.ValueKind == JsonValueKind.Object && Str(b, "ref") == repo.Branch,
                    _ => false,
                };
                return relevant ? await EnqueueAsync(http, repo, $"github:{evt}", ct) : Ignored($"event '{evt}' does not affect branch {repo.Branch}");
            }
        });

        hooks.MapPost("/azure-devops/{repositoryId:guid}", async (Guid repositoryId, HttpContext http, string? secret, CancellationToken ct) =>
        {
            var (repo, expected, body, error) = await LoadAsync(http, repositoryId, ct);
            if (error is not null) return error;
            var provided = WebhookSignatures.BasicAuthPassword(http.Request.Headers.Authorization) ?? secret;
            if (!WebhookSignatures.SecretEquals(expected!, provided))
                return Results.Problem(title: "Invalid secret", statusCode: StatusCodes.Status401Unauthorized);
            if (!TryParse(body, out var json)) return BadPayload();
            using (json)
            {
                var root = json!.RootElement;
                var eventType = Str(root, "eventType");
                var branchRef = "refs/heads/" + repo!.Branch;
                var resource = root.TryGetProperty("resource", out var r) && r.ValueKind == JsonValueKind.Object ? r : default;
                var relevant = eventType switch
                {
                    "git.push" => resource.ValueKind == JsonValueKind.Object && resource.TryGetProperty("refUpdates", out var updates)
                                  && updates.ValueKind == JsonValueKind.Array && updates.EnumerateArray().Any(u => u.ValueKind == JsonValueKind.Object && Str(u, "name") == branchRef),
                    "git.pullrequest.merged" => resource.ValueKind == JsonValueKind.Object && Str(resource, "targetRefName") == branchRef,
                    _ => false,
                };
                return relevant ? await EnqueueAsync(http, repo, $"azure-devops:{eventType}", ct) : Ignored($"event '{eventType}' does not affect branch {repo.Branch}");
            }
        });

        hooks.MapPost("/generic/{repositoryId:guid}", async (Guid repositoryId, HttpContext http, CancellationToken ct) =>
        {
            var (repo, expected, _, error) = await LoadAsync(http, repositoryId, ct);
            if (error is not null) return error;
            if (!WebhookSignatures.SecretEquals(expected!, http.Request.Headers["X-Colony-Secret"]))
                return Results.Problem(title: "Invalid secret", statusCode: StatusCodes.Status401Unauthorized);
            return await EnqueueAsync(http, repo!, "generic", ct);
        });
    }

    private static async Task<(Repository? Repo, string? Secret, byte[] Body, IResult? Error)> LoadAsync(HttpContext http, Guid repositoryId, CancellationToken ct)
    {
        var db = http.RequestServices.GetRequiredService<IColonyDbContext>();
        var repo = await db.Repositories.AsNoTracking().FirstOrDefaultAsync(r => r.Id == repositoryId, ct);
        if (repo is null) return (null, null, [], Results.Problem(title: "Repository not found", statusCode: 404));
        if (repo.WebhookSecretEncrypted is null)
            return (null, null, [], Results.Problem(title: "Webhooks are not enabled for this repository", detail: "Generate a webhook secret in the dashboard first.", statusCode: StatusCodes.Status403Forbidden));
        string secret;
        try { secret = http.RequestServices.GetRequiredService<ISecretProtector>().Unprotect(repo.WebhookSecretEncrypted); }
        catch (Exception)
        {
            return (null, null, [], Results.Problem(title: "Webhook secret unreadable", detail: "Regenerate the webhook secret.", statusCode: StatusCodes.Status409Conflict));
        }

        // Read the raw body ourselves: the HMAC must be computed over the exact bytes GitHub sent.
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await http.Request.Body.ReadAsync(buffer, ct)) > 0)
        {
            ms.Write(buffer, 0, read);
            if (ms.Length > MaxBodyBytes) return (null, null, [], Results.Problem(title: "Payload too large", statusCode: StatusCodes.Status413PayloadTooLarge));
        }
        return (repo, secret, ms.ToArray(), null);
    }

    private static async Task<IResult> EnqueueAsync(HttpContext http, Repository repo, string source, CancellationToken ct)
    {
        var jobs = http.RequestServices.GetRequiredService<IJobQueue>();
        var audit = http.RequestServices.GetRequiredService<IAuditLogger>();
        var job = await jobs.EnqueueAsync(repo.WorkspaceId, repo.Id, JobKind.IncrementalIndex, JobTrigger.Webhook, JobKeys.Index(repo.Id), ct: ct);
        await audit.LogAsync(new ActorContext(ActorType.System, "webhook:" + source, repo.WorkspaceId), "repository.webhook", "repository", repo.Id.ToString(), new { source, jobId = job.Id }, ct);
        return Results.Accepted(value: new { queued = true, jobId = job.Id });
    }

    private static bool TryParse(byte[] body, out JsonDocument? doc)
    {
        try
        {
            doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return true;
            doc.Dispose();
            doc = null;
            return false;
        }
        catch (JsonException) { doc = null; return false; }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static IResult BadPayload() => Results.Problem(title: "Invalid payload", detail: "Expected a JSON object.", statusCode: StatusCodes.Status400BadRequest);

    private static IResult Ignored(string reason) => Results.Ok(new { queued = false, reason });
}
