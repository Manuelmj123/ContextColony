using ContextColony.Application.Abstractions;
using ContextColony.Application.Contracts;
using ContextColony.Application.Knowledge;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Mcp.Tools;

internal static class ToolHelpers
{
    public static string Required(string? value, string name, int maxLength = 4000)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new McpToolInputException($"'{name}' is required.");
        var v = value.Trim();
        if (v.Length > maxLength) throw new McpToolInputException($"'{name}' is too long (max {maxLength} characters).");
        return v;
    }

    public static string? Optional(string? value, string name, int maxLength = 4000)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (v.Length > maxLength) throw new McpToolInputException($"'{name}' is too long (max {maxLength} characters).");
        return v;
    }

    public static string Cap(string text, int maxTokens) => McpFormat.Cap(text, maxTokens);

    public static int Clamp(int? value, int @default, int min, int max) => Math.Clamp(value ?? @default, min, max);

    public static T ParseEnum<T>(string? value, string name) where T : struct, Enum
    {
        if (!string.IsNullOrWhiteSpace(value)
            && Enum.TryParse<T>(value.Trim().Replace("-", "").Replace("_", "").Replace(" ", ""), ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed))
            return parsed;
        throw new McpToolInputException($"Invalid {name} '{value}'. Valid values: {string.Join(", ", Enum.GetNames<T>())}.");
    }

    public static IReadOnlyList<T>? ParseEnums<T>(string[]? values, string name) where T : struct, Enum
    {
        if (values is null || values.Length == 0) return null;
        return values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => ParseEnum<T>(v, name)).Distinct().ToList();
    }

    public static Guid ParseId(string? value, string name)
    {
        if (Guid.TryParse(value?.Trim().Trim('`'), out var id)) return id;
        throw new McpToolInputException($"'{name}' must be a knowledge id (GUID) as shown in tool results, got '{value}'.");
    }

    /// <summary>Resolves repository names or ids (case-insensitive) visible to the actor.</summary>
    public static async Task<IReadOnlyList<Guid>?> ResolveRepositoriesAsync(IColonyDbContext db, ActorContext actor, string[]? repositories, CancellationToken ct)
    {
        if (repositories is null || repositories.Length == 0) return null;
        var all = await db.Repositories.AsNoTracking().Where(r => r.WorkspaceId == actor.WorkspaceId)
            .Select(r => new { r.Id, r.Name }).ToListAsync(ct);
        var visible = all.Where(r => actor.CanAccessRepository(r.Id)).ToList();
        var result = new List<Guid>();
        foreach (var raw in repositories.Where(r => !string.IsNullOrWhiteSpace(r)))
        {
            var key = raw.Trim();
            var match = visible.FirstOrDefault(r => r.Id.ToString().Equals(key, StringComparison.OrdinalIgnoreCase) || r.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (match is null)
                throw new McpToolInputException($"Unknown or inaccessible repository '{key}'. Available: {(visible.Count == 0 ? "(none)" : string.Join(", ", visible.Select(v => v.Name)))}.");
            result.Add(match.Id);
        }
        return result.Count == 0 ? null : result.Distinct().ToList();
    }

    public static SearchScope Scope(ActorContext actor, IReadOnlyList<Guid>? repositoryIds = null) =>
        new(actor.WorkspaceId, actor.AllowedRepositoryIds, repositoryIds);

    public static double BestScore(IEnumerable<KnowledgeHitDto> hits) => hits.Select(h => h.Score).DefaultIfEmpty(0).Max();

    /// <summary>
    /// Parses evidence references: <c>path</c>, <c>path:42</c>, <c>path:10-30</c>, optionally prefixed with
    /// <c>repository@</c> (e.g. <c>orders-api@src/Orders/OrderService.cs:40-72</c>), or a URL (PR/issue link).
    /// </summary>
    public static IReadOnlyList<EvidenceInput>? ParseEvidence(string[]? evidence, string? defaultRepository)
    {
        if (evidence is null || evidence.Length == 0) return null;
        var list = new List<EvidenceInput>();
        foreach (var raw in evidence.Where(e => !string.IsNullOrWhiteSpace(e)).Take(20))
        {
            var e = raw.Trim();
            if (e.Length > 1000) throw new McpToolInputException("Evidence references must be shorter than 1000 characters.");
            if (e.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || e.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new EvidenceInput(defaultRepository, null, Url: e));
                continue;
            }
            var repo = defaultRepository;
            var at = e.IndexOf('@');
            if (at > 0 && e.IndexOf('/') is var slash && (slash < 0 || at < slash))
            {
                repo = e[..at];
                e = e[(at + 1)..];
            }
            int? start = null, end = null;
            var colon = e.LastIndexOf(':');
            if (colon > 1 && colon < e.Length - 1)
            {
                var range = e[(colon + 1)..].Replace("L", "");
                var parts = range.Split('-', 2);
                if (int.TryParse(parts[0], out var s))
                {
                    start = s;
                    end = parts.Length == 2 && int.TryParse(parts[1], out var en) ? en : s;
                    e = e[..colon];
                }
            }
            list.Add(new EvidenceInput(repo, e.Replace('\\', '/').TrimStart('/'), start, end));
        }
        return list;
    }
}
