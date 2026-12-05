using System.Text.Json;
using ContextColony.Api.Contracts;
using ContextColony.Application.Abstractions;
using ContextColony.Application.Contracts;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Api.Services;

public static class Mapping
{
    public static RepositorySummaryDto ToSummary(this Repository r) => new(
        r.Id, r.Name, r.Provider, r.Source, r.Branch, r.Status, r.Profile.Summary, r.Profile.Purpose,
        r.Profile.Languages, r.Profile.Frameworks, r.FileCount, r.SymbolCount, r.LastIndexedCommit, r.LastIndexedAt, r.LastError);

    public static JobDto ToDto(this IndexingJob j, string? repositoryName) => new(
        j.Id, j.RepositoryId, repositoryName, j.Kind, j.Status, j.Trigger, j.Progress, j.Message, j.Error, j.Attempts,
        ParseJson(j.Stats), j.CreatedAt, j.StartedAt, j.CompletedAt);

    public static JsonElement? ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    /// <summary>Jobs with repository names resolved in one query.</summary>
    public static async Task<List<JobDto>> ToDtosAsync(this IQueryable<IndexingJob> query, IColonyDbContext db, CancellationToken ct)
    {
        var jobs = await query.AsNoTracking().ToListAsync(ct);
        var repoIds = jobs.Where(j => j.RepositoryId != null).Select(j => j.RepositoryId!.Value).Distinct().ToList();
        var names = repoIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Repositories.AsNoTracking().Where(r => repoIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Name, ct);
        return jobs.Select(j => j.ToDto(j.RepositoryId is { } id && names.TryGetValue(id, out var n) ? n : null)).ToList();
    }

    public static async Task<JobDto> ToDtoAsync(this IndexingJob job, IColonyDbContext db, CancellationToken ct)
    {
        string? name = null;
        if (job.RepositoryId is { } rid)
            name = await db.Repositories.AsNoTracking().Where(r => r.Id == rid).Select(r => r.Name).FirstOrDefaultAsync(ct);
        return job.ToDto(name);
    }

    public static IReadOnlyList<string> ScopeNames(AgentScopes scopes) =>
        new[] { AgentScopes.Read, AgentScopes.Contribute, AgentScopes.Review }.Where(s => scopes.HasFlag(s)).Select(s => s.ToString()).ToList();

    public static bool TryParseScopes(IEnumerable<string>? names, out AgentScopes scopes)
    {
        scopes = AgentScopes.None;
        foreach (var n in names ?? [])
        {
            if (!Enum.TryParse<AgentScopes>(n?.Trim(), ignoreCase: true, out var s) || s == AgentScopes.None || !Enum.IsDefined(s)) return false;
            scopes |= s;
        }
        return true;
    }

    public static AgentDto ToDto(this Agent a, int invocations7d, int contributions) => new(
        a.Id, a.Name, a.Kind, a.KeyPrefix, ScopeNames(a.Scopes), a.RepositoryAllowList, a.Revoked, a.CreatedAt, a.LastSeenAt, invocations7d, contributions);

    public static CredentialDto ToDto(this Credential c) => new(c.Id, c.WorkspaceId, c.Name, c.Kind, c.Hint, c.CreatedAt);

    public static string Hint(string secret) => secret.Length <= 8 ? "••••" : "••••" + secret[^4..];
}
