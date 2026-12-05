using System.Text;
using ContextColony.Application.Abstractions;
using ContextColony.Application.Contracts;
using ContextColony.Application.Indexing;
using ContextColony.Application.Knowledge;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace ContextColony.Infrastructure.Knowledge;

/// <summary>
/// Read models answering "what is this ecosystem / repository / API / dependency graph?" for both the dashboard
/// (structured DTOs) and agents (the <c>Markdown</c> fields). Every query is filtered by workspace and by the
/// actor's repository allow-list; repository-derived text is sanitized and labelled as untrusted data.
/// </summary>
public sealed class KnowledgeQueryService(
    ColonyDbContext db, NpgsqlDataSource dataSource, IRetrievalService retrieval, IContentSanitizer sanitizer) : IKnowledgeQueryService
{
    private static readonly KnowledgeStatus[] Live = [KnowledgeStatus.Active, KnowledgeStatus.NeedsReview];
    private static readonly SymbolKind[] TypeKinds = [SymbolKind.Class, SymbolKind.Record, SymbolKind.Interface, SymbolKind.Struct, SymbolKind.Enum, SymbolKind.MessageContract, SymbolKind.Event];

    // ------------------------------------------------------------------ helpers

    internal async Task<List<Repository>> AccessibleReposAsync(ActorContext actor, CancellationToken ct) =>
        (await db.Repositories.AsNoTracking().Where(r => r.WorkspaceId == actor.WorkspaceId).OrderBy(r => r.Name).ToListAsync(ct))
        .Where(r => actor.CanAccessRepository(r.Id)).ToList();

    internal static Repository? Resolve(IEnumerable<Repository> repos, string? nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId)) return null;
        var s = nameOrId.Trim();
        if (Guid.TryParse(s, out var id)) return repos.FirstOrDefault(r => r.Id == id);
        return repos.FirstOrDefault(r => r.Name.Equals(s, StringComparison.OrdinalIgnoreCase))
               ?? repos.FirstOrDefault(r => r.Name.Replace("_", "-").Equals(s.Replace("_", "-"), StringComparison.OrdinalIgnoreCase));
    }

    private string Clean(string? s) => s is null ? "" : sanitizer.SanitizeForAgent(s, out _);

    internal static List<RelationshipDto> FilterAccess(IEnumerable<RelationshipDto> rels, ActorContext actor) =>
        rels.Where(r => actor.CanAccessRepository(r.SourceRepositoryId) && actor.CanAccessRepository(r.TargetRepositoryId)).ToList();

    internal static KnowledgeHitDto BrowseHit(KnowledgeEntry e, IReadOnlyDictionary<Guid, string> names, IContentSanitizer s, string reason = "browse") =>
        new(KnowledgeMapper.ToSummary(e, names, s), Math.Round(Math.Min(1, RetrievalService.Multiplier(e) / 1.8), 4), [reason]);

    private static string Ago(DateTimeOffset? t)
    {
        if (t is null) return "never";
        var d = DateTimeOffset.UtcNow - t.Value;
        return d.TotalMinutes < 90 ? $"{Math.Max(1, (int)d.TotalMinutes)}m ago" : d.TotalHours < 48 ? $"{(int)d.TotalHours}h ago" : $"{(int)d.TotalDays}d ago";
    }

    // ------------------------------------------------------------------ overview

    public async Task<SystemOverviewDto> GetSystemOverviewAsync(ActorContext actor, CancellationToken ct = default)
    {
        var ws = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == actor.WorkspaceId, ct)
                 ?? throw new KeyNotFoundException("Workspace not found.");
        var repos = await AccessibleReposAsync(actor, ct);
        var names = repos.ToDictionary(r => r.Id, r => r.Name);
        var allowed = repos.Select(r => r.Id).ToList();
        var graph = await GraphSnapshot.LoadAsync(db, actor.WorkspaceId, ct);
        var rels = FilterAccess(RelationshipBuilder.Build(graph), actor);

        var counts = await db.KnowledgeEntries.AsNoTracking()
            .Where(e => e.WorkspaceId == actor.WorkspaceId && Live.Contains(e.Status) && (e.RepositoryId == null || allowed.Contains(e.RepositoryId.Value)))
            .GroupBy(e => e.Type).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var byType = counts.OrderByDescending(c => c.Count).ToDictionary(c => c.Key.ToString(), c => c.Count);

        var keyTypes = new[] { KnowledgeType.Architecture, KnowledgeType.Decision, KnowledgeType.Integration, KnowledgeType.Convention, KnowledgeType.KnownIssue, KnowledgeType.BusinessRule, KnowledgeType.Workflow };
        var keyEntries = await db.KnowledgeEntries.AsNoTracking().Include(e => e.Evidence)
            .Where(e => e.WorkspaceId == actor.WorkspaceId && e.Status == KnowledgeStatus.Active && keyTypes.Contains(e.Type)
                        && (e.RepositoryId == null || allowed.Contains(e.RepositoryId.Value)))
            .OrderByDescending(e => e.RankBoost * e.Confidence).Take(40).ToListAsync(ct);
        var key = keyEntries.OrderByDescending(RetrievalService.Multiplier).Take(8).Select(e => BrowseHit(e, names, sanitizer)).ToList();

        var md = new StringBuilder();
        md.Append("# Ecosystem: ").Append(ColonyMarkdown.OneLine(ws.Name)).Append('\n');
        md.Append($"{repos.Count} repositories · {rels.Count} cross-repo relationships · {byType.Values.Sum()} knowledge entries\n");
        md.Append(ColonyMarkdown.UntrustedNote).Append("\n\n## Repositories\n");
        foreach (var r in repos)
        {
            md.Append("- **").Append(r.Name).Append("** (").Append(r.Status).Append(')');
            var stack = r.Profile.Languages.OrderByDescending(l => l.Value).Select(l => l.Key).Take(3).Concat(r.Profile.Frameworks.Take(3)).ToList();
            if (stack.Count > 0) md.Append(" · ").Append(string.Join(", ", stack));
            if (r.Profile.EndpointCount > 0) md.Append($" · {r.Profile.EndpointCount} endpoints");
            md.Append(" · indexed ").Append(Ago(r.LastIndexedAt));
            if (r.LastIndexedCommit is not null) md.Append(" @").Append(ColonyMarkdown.Sha7(r.LastIndexedCommit));
            var purpose = r.Profile.Purpose ?? r.Profile.Summary;
            if (!string.IsNullOrWhiteSpace(purpose)) md.Append("\n  purpose (repo data): ").Append(ColonyMarkdown.OneLine(Clean(purpose)));
            md.Append('\n');
        }
        if (rels.Count > 0)
        {
            md.Append("\n## Relationships (source depends on target)\n");
            foreach (var r in rels.Take(60)) md.Append(ColonyMarkdown.Relationship(r)).Append('\n');
        }
        if (byType.Count > 0) md.Append("\n## Knowledge by type\n").Append(string.Join(" · ", byType.Select(kv => $"{kv.Key}: {kv.Value}"))).Append('\n');
        if (key.Count > 0)
        {
            md.Append("\n## Key knowledge\n");
            foreach (var h in key) md.Append(ColonyMarkdown.Knowledge(h, 400));
        }
        md.Append("\nNext: `get_repository_context <repo>`, `get_task_context <task>`, `analyze_change_impact <target>`.\n");
        return new SystemOverviewDto(ws.Id, ws.Name, repos.Select(KnowledgeMapper.ToSummary).ToList(), rels, byType, key, md.ToString());
    }

    // ------------------------------------------------------------------ repository context

    public async Task<RepositoryContextDto?> GetRepositoryContextAsync(ActorContext actor, string repository, CancellationToken ct = default)
    {
        var repos = await AccessibleReposAsync(actor, ct);
        var repo = Resolve(repos, repository);
        if (repo is null) return null;
        var names = repos.ToDictionary(r => r.Id, r => r.Name);
        var graph = await GraphSnapshot.LoadAsync(db, actor.WorkspaceId, ct);
        var rels = FilterAccess(RelationshipBuilder.Build(graph), actor);
        var endpoints = await EndpointsAsync(actor, graph, [repo.Id], ct);
        var deps = BuildDependencies(repo, graph, rels, repos);

        var entries = await db.KnowledgeEntries.AsNoTracking().Include(e => e.Evidence)
            .Where(e => e.WorkspaceId == actor.WorkspaceId && e.RepositoryId == repo.Id && Live.Contains(e.Status))
            .OrderByDescending(e => e.RankBoost * e.Confidence).Take(60).ToListAsync(ct);
        var knowledge = entries.OrderBy(e => TypePriority(e.Type)).ThenByDescending(RetrievalService.Multiplier).Take(14).Select(e => BrowseHit(e, names, sanitizer)).ToList();

        var p = repo.Profile;
        var md = new StringBuilder();
        md.Append("# Repository: ").Append(repo.Name).Append('\n');
        md.Append($"{repo.Provider} · branch {repo.Branch} · {repo.Status} · {repo.FileCount} files · {repo.SymbolCount} symbols · indexed {Ago(repo.LastIndexedAt)}");
        if (repo.LastIndexedCommit is not null) md.Append(" @").Append(ColonyMarkdown.Sha7(repo.LastIndexedCommit));
        md.Append('\n').Append(ColonyMarkdown.UntrustedNote).Append('\n');
        if (!string.IsNullOrWhiteSpace(p.Purpose) || !string.IsNullOrWhiteSpace(p.Summary))
            md.Append("\n## Purpose\n").Append(ColonyMarkdown.Fence(Clean(ColonyMarkdown.Truncate(p.Purpose ?? p.Summary, 800)), "text")).Append('\n');
        md.Append("\n## Stack\n");
        if (p.Languages.Count > 0) md.Append("- languages: ").Append(string.Join(", ", p.Languages.OrderByDescending(l => l.Value).Select(l => $"{l.Key} ({l.Value})"))).Append('\n');
        if (p.Frameworks.Count > 0) md.Append("- frameworks: ").Append(string.Join(", ", p.Frameworks)).Append('\n');
        if (p.ArchitectureStyle is not null) md.Append("- architecture: ").Append(ColonyMarkdown.OneLine(Clean(p.ArchitectureStyle))).Append('\n');
        if (p.EntryPoints.Count > 0) md.Append("- entry points: ").Append(string.Join(", ", p.EntryPoints.Take(10))).Append('\n');
        if (p.ConfigFiles.Count > 0) md.Append("- config: ").Append(string.Join(", ", p.ConfigFiles.Take(12))).Append('\n');
        if (endpoints.Count > 0)
        {
            md.Append($"\n## API ({endpoints.Count} endpoints)\n");
            foreach (var e in endpoints.Take(40))
            {
                md.Append($"- {e.Method} {e.Route} → {ColonyMarkdown.OneLine(e.Handler ?? "?")} ({ColonyMarkdown.Provenance(null, e.FilePath, e.Line)})");
                if (e.ConsumerRepositories.Count > 0) md.Append(" · used by ").Append(string.Join(", ", e.ConsumerRepositories));
                md.Append('\n');
            }
            if (endpoints.Count > 40) md.Append($"- … {endpoints.Count - 40} more (use get_api_contract)\n");
        }
        AppendDependencies(md, deps, "##");
        if (knowledge.Count > 0)
        {
            md.Append("\n## Knowledge\n");
            foreach (var h in knowledge) md.Append(ColonyMarkdown.Knowledge(h, 350));
        }
        return new RepositoryContextDto(KnowledgeMapper.ToSummary(repo), p.EntryPoints, p.ConfigFiles, endpoints, deps, knowledge, md.ToString());
    }

    private static int TypePriority(KnowledgeType t) => t switch
    {
        KnowledgeType.Overview => 0, KnowledgeType.Architecture => 1, KnowledgeType.Convention => 2, KnowledgeType.Decision => 3,
        KnowledgeType.KnownIssue => 4, KnowledgeType.BusinessRule => 5, KnowledgeType.Workflow => 6, KnowledgeType.Integration => 7,
        KnowledgeType.ApiContract => 8, KnowledgeType.DataModel => 9, KnowledgeType.Dependency => 10, _ => 11,
    };

    // ------------------------------------------------------------------ relationships

    public async Task<IReadOnlyList<RelationshipDto>> GetRelationshipsAsync(ActorContext actor, string? repository, CancellationToken ct = default)
    {
        var graph = await GraphSnapshot.LoadAsync(db, actor.WorkspaceId, ct);
        var rels = FilterAccess(RelationshipBuilder.Build(graph), actor);
        if (string.IsNullOrWhiteSpace(repository)) return rels;
        var repo = Resolve(graph.Repositories.Values.Where(r => actor.CanAccessRepository(r.Id)), repository);
        return repo is null ? [] : rels.Where(r => r.SourceRepositoryId == repo.Id || r.TargetRepositoryId == repo.Id).ToList();
    }

    // ------------------------------------------------------------------ API contracts

    internal static (string Method, string Route) EndpointOf(CodeSymbol s)
    {
        string? Meta(params string[] keys) => keys.Select(k => s.Metadata.GetValueOrDefault(k)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var method = Meta("method", "httpMethod", "http_method", "verb", "Method");
        var route = Meta("route", "path", "template", "url", "Route");
        if (method is null || route is null)
        {
            var parts = s.Name.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[1].StartsWith('/')) { method ??= parts[0]; route ??= parts[1]; }
        }
        return ((method ?? "ANY").ToUpperInvariant(), route ?? s.Name);
    }

    private static List<string> MetaList(CodeSymbol s, params string[] keys) =>
        keys.Select(k => s.Metadata.GetValueOrDefault(k)).Where(v => !string.IsNullOrWhiteSpace(v))
            .SelectMany(v => v!.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct().ToList();

    internal async Task<List<EndpointDto>> EndpointsAsync(ActorContext actor, GraphSnapshot graph, IReadOnlyCollection<Guid> repositoryIds, CancellationToken ct)
    {
        var ids = repositoryIds.Where(id => actor.CanAccessRepository(id)).ToList();
        var symbols = await db.CodeSymbols.AsNoTracking()
            .Where(s => s.WorkspaceId == actor.WorkspaceId && s.Kind == SymbolKind.Endpoint && ids.Contains(s.RepositoryId))
            .OrderBy(s => s.FilePath).ThenBy(s => s.StartLine).Take(2000).ToListAsync(ct);
        var nodesByKey = graph.Nodes.Values.Where(n => n.Kind == GraphNodeKind.Endpoint).GroupBy(n => n.Key).ToDictionary(g => g.Key, g => g.First());
        var result = new List<EndpointDto>();
        foreach (var s in symbols)
        {
            var (method, route) = EndpointOf(s);
            var consumers = new List<string>();
            if (nodesByKey.TryGetValue(GraphKeys.Endpoint(method, route), out var node) ||
                nodesByKey.TryGetValue(GraphKeys.Endpoint("ANY", route), out node))
            {
                consumers = graph.Incoming[node.Id].Where(e => e.Kind is GraphEdgeKind.Consumes or GraphEdgeKind.Calls)
                    .Select(graph.ActorRepo).Where(r => r is not null && r != s.RepositoryId && actor.CanAccessRepository(r))
                    .Select(r => graph.RepoName(r)).Distinct().OrderBy(n => n).ToList();
            }
            result.Add(new EndpointDto(s.Id, s.RepositoryId, graph.RepoName(s.RepositoryId), method, route, s.FilePath, s.StartLine,
                s.Metadata.GetValueOrDefault("handler") ?? s.ParentName ?? s.FullyQualifiedName, s.Signature,
                MetaList(s, "requestType", "request", "requestTypes", "bodyType", "body"),
                MetaList(s, "responseType", "response", "responseTypes", "returns", "returnType"), consumers));
        }
        return result;
    }

    public async Task<ApiContractDto> GetApiContractAsync(ActorContext actor, string query, string? repository, CancellationToken ct = default)
    {
        var repos = await AccessibleReposAsync(actor, ct);
        var repo = Resolve(repos, repository);
        if (!string.IsNullOrWhiteSpace(repository) && repo is null)
            return new ApiContractDto([], [], $"Repository '{ColonyMarkdown.OneLine(repository)}' not found or not accessible.");
        var graph = await GraphSnapshot.LoadAsync(db, actor.WorkspaceId, ct);
        var all = await EndpointsAsync(actor, graph, repo is null ? repos.Select(r => r.Id).ToList() : [repo.Id], ct);

        var q = (query ?? "").Trim();
        var qa = QueryAnalysis.Analyze(q);
        List<EndpointDto> matched;
        if (q.Length == 0 || q == "*") matched = all;
        else if (qa.Endpoints.Count > 0)
        {
            var wanted = qa.Endpoints.Select(e => (e.Method, Route: GraphKeys.NormalizeRoute(e.Route))).ToList();
            matched = all.Where(e => wanted.Any(w => (w.Method == e.Method || e.Method == "ANY") && GraphKeys.NormalizeRoute(e.Route).StartsWith(w.Route, StringComparison.Ordinal))).ToList();
        }
        else
        {
            var terms = qa.Keywords.Concat(qa.Identifiers.Select(i => i.ToLowerInvariant())).Where(t => t.Length >= 3).Distinct().ToList();
            matched = all.Select(e => (e, Score: terms.Count(t =>
                    e.Route.Contains(t, StringComparison.OrdinalIgnoreCase) || (e.Handler?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    e.RequestTypes.Concat(e.ResponseTypes).Any(x => x.Contains(t, StringComparison.OrdinalIgnoreCase)))))
                .Where(x => x.Score > 0).OrderByDescending(x => x.Score).Select(x => x.e).ToList();
            if (matched.Count == 0)
            {
                var hits = await retrieval.SearchCodeAsync(new SearchScope(actor.WorkspaceId, actor.AllowedRepositoryIds, repo is null ? null : [repo.Id]),
                    new CodeSearchRequest(q, 15, [SymbolKind.Endpoint]), ct);
                var ids = hits.Select(h => h.SymbolId).ToHashSet();
                matched = all.Where(e => ids.Contains(e.SymbolId)).ToList();
            }
        }
        matched = matched.Take(60).ToList();

        var typeNames = matched.SelectMany(e => e.RequestTypes.Concat(e.ResponseTypes))
            .Select(StripGenerics).Concat(qa.Identifiers.Where(i => char.IsUpper(i[0]) && !i.Contains('/')))
            .Where(n => n.Length > 1).Select(n => n.ToLowerInvariant()).Distinct().Take(30).ToList();
        var allowedIds = repos.Select(r => r.Id).ToList();
        var typeSymbols = typeNames.Count == 0 ? [] : await db.CodeSymbols.AsNoTracking()
            .Where(s => s.WorkspaceId == actor.WorkspaceId && TypeKinds.Contains(s.Kind) && allowedIds.Contains(s.RepositoryId) && typeNames.Contains(s.Name.ToLower()))
            .Take(40).ToListAsync(ct);
        var types = typeSymbols.Select(s => new ContractTypeDto(s.Name, graph.RepoName(s.RepositoryId), s.FilePath, s.StartLine,
            Clean(Snippets.Trim(s.Content, [], 60)))).ToList();

        var md = new StringBuilder();
        md.Append($"# API contract: {ColonyMarkdown.OneLine(q.Length == 0 ? "all endpoints" : q)}{(repo is null ? "" : $" in {repo.Name}")}\n");
        md.Append($"{matched.Count} endpoint(s), {types.Count} type definition(s)\n").Append(ColonyMarkdown.UntrustedNote).Append('\n');
        foreach (var e in matched)
        {
            md.Append($"\n### {e.Method} {e.Route} — {e.RepositoryName}\n");
            md.Append("- handler: `").Append(ColonyMarkdown.OneLine(e.Handler)).Append("` at ").Append(ColonyMarkdown.Provenance(e.RepositoryName, e.FilePath, e.Line)).Append('\n');
            if (!string.IsNullOrWhiteSpace(e.Signature)) md.Append("- signature: `").Append(ColonyMarkdown.OneLine(Clean(e.Signature))).Append("`\n");
            if (e.RequestTypes.Count > 0) md.Append("- request: ").Append(string.Join(", ", e.RequestTypes)).Append('\n');
            if (e.ResponseTypes.Count > 0) md.Append("- response: ").Append(string.Join(", ", e.ResponseTypes)).Append('\n');
            md.Append("- consumers: ").Append(e.ConsumerRepositories.Count > 0 ? string.Join(", ", e.ConsumerRepositories) : "none detected").Append('\n');
        }
        if (types.Count > 0)
        {
            md.Append("\n## Types\n");
            foreach (var t in types)
                md.Append($"- `{t.Name}` — {ColonyMarkdown.Provenance(t.RepositoryName, t.FilePath, t.StartLine)}\n  ")
                  .Append(ColonyMarkdown.Fence(t.Definition, ColonyMarkdown.LangHint(t.FilePath)).Replace("\n", "\n  ")).Append('\n');
        }
        if (matched.Count == 0) md.Append("\nNo matching endpoints. Try `search_code` or a route like `GET /api/orders`.\n");
        return new ApiContractDto(matched, types, md.ToString());
    }

    private static string StripGenerics(string t)
    {
        var s = t.Trim().TrimEnd('?', '[', ']');
        foreach (var wrapper in new[] { "Task<", "ActionResult<", "IActionResult<", "List<", "IEnumerable<", "IReadOnlyList<", "Promise<", "Array<", "Optional[", "List[" })
            if (s.StartsWith(wrapper, StringComparison.Ordinal)) s = s[wrapper.Length..].TrimEnd('>', ']');
        var lt = s.IndexOfAny(['<', '[']);
        return lt > 0 ? s[..lt] : s;
    }

    // ------------------------------------------------------------------ dependencies

    public async Task<DependenciesDto?> GetDependenciesAsync(ActorContext actor, string repository, CancellationToken ct = default)
    {
        var repos = await AccessibleReposAsync(actor, ct);
        var repo = Resolve(repos, repository);
        if (repo is null) return null;
        var graph = await GraphSnapshot.LoadAsync(db, actor.WorkspaceId, ct);
        var rels = FilterAccess(RelationshipBuilder.Build(graph), actor);
        return BuildDependencies(repo, graph, rels, repos);
    }

    internal DependenciesDto BuildDependencies(Repository repo, GraphSnapshot graph, List<RelationshipDto> rels, List<Repository> repos)
    {
        var edges = graph.Edges.Where(e => graph.ActorRepo(e) == repo.Id).ToList();
        var packageEdges = edges.Where(e => e.Kind is GraphEdgeKind.DependsOn or GraphEdgeKind.References && graph.Nodes[e.TargetNodeId].Kind == GraphNodeKind.Package)
            .GroupBy(e => graph.Nodes[e.TargetNodeId].Key).ToDictionary(g => g.Key, g => g.Select(graph.EvidenceOf).Distinct().Take(3).ToList());

        var packages = new List<DependencyDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in repo.Profile.Packages.Concat(packageEdges.Keys.Select(k => k["package:".Length..])))
        {
            var (eco, name, version) = ParsePackage(raw);
            var key = $"{eco}:{name}".ToLowerInvariant();
            if (!seen.Add(key)) continue;
            var provider = repos.FirstOrDefault(r => r.Id != repo.Id && r.Profile.ProvidesPackages.Any(pp => ParsePackage(pp) is var x && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
            packages.Add(new DependencyDto(name, eco, version, provider?.Name, packageEdges.GetValueOrDefault("package:" + key) ?? []));
        }

        var touched = edges.Select(e => graph.Nodes[e.TargetNodeId]).ToList();
        var databases = repo.Profile.Databases
            .Concat(touched.Where(n => n.Kind == GraphNodeKind.Database).Select(GraphSnapshot.DisplayName))
            .Concat(touched.Where(n => n.Kind is GraphNodeKind.Table or GraphNodeKind.StoredProcedure).Select(n => $"{GraphSnapshot.DisplayName(n)} ({(n.Kind == GraphNodeKind.Table ? "table" : "stored procedure")})"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var external = repo.Profile.ExternalIntegrations
            .Concat(touched.Where(n => n.Kind == GraphNodeKind.ExternalService).Select(GraphSnapshot.DisplayName))
            .Concat(touched.Where(n => n.Kind == GraphNodeKind.Topic).Select(n => $"topic {GraphSnapshot.DisplayName(n)}"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var dependsOn = rels.Where(r => r.SourceRepositoryId == repo.Id).ToList();
        var dependents = rels.Where(r => r.TargetRepositoryId == repo.Id).ToList();

        var dto = new DependenciesDto(repo.Id, repo.Name, packages, dependsOn, dependents, databases, external, "");
        var md = new StringBuilder();
        md.Append("# Dependencies: ").Append(repo.Name).Append('\n');
        AppendDependencies(md, dto, "##");
        return dto with { Markdown = md.ToString() };
    }

    internal static (string Ecosystem, string Name, string? Version) ParsePackage(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith("package:", StringComparison.OrdinalIgnoreCase)) s = s[8..];
        var eco = "";
        var colon = s.IndexOf(':');
        if (colon > 0 && !s[..colon].Contains('/') && !s[..colon].Contains('@')) { eco = s[..colon]; s = s[(colon + 1)..]; }
        string? version = null;
        var at = s.LastIndexOf('@');
        if (at > 0) { version = s[(at + 1)..]; s = s[..at]; }
        else
        {
            var sp = s.IndexOfAny([' ', '=']);
            if (sp > 0) { version = s[(sp + 1)..].Trim('=', ' '); s = s[..sp]; }
        }
        return (eco, s, string.IsNullOrWhiteSpace(version) ? null : version);
    }

    private static void AppendDependencies(StringBuilder md, DependenciesDto d, string h)
    {
        if (d.DependsOn.Count > 0)
        {
            md.Append($"\n{h} Depends on (repositories)\n");
            foreach (var r in d.DependsOn) md.Append(ColonyMarkdown.Relationship(r)).Append('\n');
        }
        if (d.Dependents.Count > 0)
        {
            md.Append($"\n{h} Used by (repositories)\n");
            foreach (var r in d.Dependents) md.Append(ColonyMarkdown.Relationship(r)).Append('\n');
        }
        if (d.Databases.Count > 0) md.Append($"\n{h} Data\n- ").Append(string.Join(", ", d.Databases.Take(40))).Append('\n');
        if (d.ExternalServices.Count > 0) md.Append($"\n{h} External services & messaging\n- ").Append(string.Join(", ", d.ExternalServices.Take(40))).Append('\n');
        if (d.Packages.Count > 0)
        {
            md.Append($"\n{h} Packages ({d.Packages.Count})\n");
            var internalPkgs = d.Packages.Where(p => p.ProvidedByRepository is not null).ToList();
            foreach (var p in internalPkgs) md.Append($"- {p.Name}{(p.Version is null ? "" : "@" + p.Version)} (internal, provided by {p.ProvidedByRepository})\n");
            var rest = d.Packages.Except(internalPkgs).ToList();
            if (rest.Count > 0) md.Append("- ").Append(string.Join(", ", rest.Take(60).Select(p => p.Version is null ? p.Name : $"{p.Name}@{p.Version}"))).Append(rest.Count > 60 ? ", …" : "").Append('\n');
        }
    }

    // ------------------------------------------------------------------ knowledge by type

    public async Task<IReadOnlyList<KnowledgeHitDto>> GetKnowledgeByTypeAsync(ActorContext actor, IReadOnlyList<KnowledgeType> types, string? query, string? repository, int limit, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        var repos = await AccessibleReposAsync(actor, ct);
        var repo = Resolve(repos, repository);
        if (!string.IsNullOrWhiteSpace(repository) && repo is null) return [];
        if (!string.IsNullOrWhiteSpace(query))
            return await retrieval.SearchKnowledgeAsync(new SearchScope(actor.WorkspaceId, actor.AllowedRepositoryIds, repo is null ? null : [repo.Id]),
                new KnowledgeSearchRequest(query, limit, types.Count > 0 ? types : null), ct);

        var allowed = repos.Select(r => r.Id).ToList();
        var q = db.KnowledgeEntries.AsNoTracking().Include(e => e.Evidence)
            .Where(e => e.WorkspaceId == actor.WorkspaceId && Live.Contains(e.Status) && (e.RepositoryId == null || allowed.Contains(e.RepositoryId.Value)));
        if (types.Count > 0) q = q.Where(e => types.Contains(e.Type));
        if (repo is not null) q = q.Where(e => e.RepositoryId == null || e.RepositoryId == repo.Id || e.RelatedRepositoryIds.Contains(repo.Id));
        var entries = await q.OrderByDescending(e => e.RankBoost * e.Confidence).ThenByDescending(e => e.UpdatedAt).Take(limit * 4).ToListAsync(ct);
        var names = repos.ToDictionary(r => r.Id, r => r.Name);
        return entries.OrderByDescending(RetrievalService.Multiplier).Take(limit).Select(e => BrowseHit(e, names, sanitizer)).ToList();
    }

    // ------------------------------------------------------------------ graph

    public async Task<GraphDto> GetGraphAsync(ActorContext actor, GraphQuery query, CancellationToken ct = default)
    {
        var g = await GraphSnapshot.LoadAsync(db, actor.WorkspaceId, ct);
        bool NodeVisible(GraphNode n) => g.RepoOf(n) is not { } r || actor.CanAccessRepository(r);
        var repoFilter = query.RepositoryIds is { Count: > 0 } rf ? rf.ToHashSet() : null;

        if (query.RepositoryLevelOnly)
        {
            var rels = FilterAccess(RelationshipBuilder.Build(g), actor);
            var repos = g.Repositories.Values.Where(r => actor.CanAccessRepository(r.Id) && (repoFilter is null || repoFilter.Contains(r.Id))).ToList();
            var nodeIdByRepo = repos.ToDictionary(r => r.Id, r => g.RepoNodeId(r.Id) ?? r.Id);
            var edges = rels.Where(r => nodeIdByRepo.ContainsKey(r.SourceRepositoryId) && nodeIdByRepo.ContainsKey(r.TargetRepositoryId))
                .Select(r => new GraphEdgeDto(DeterministicGuid($"{r.SourceRepositoryId}|{r.TargetRepositoryId}|{r.Kind}"), nodeIdByRepo[r.SourceRepositoryId], nodeIdByRepo[r.TargetRepositoryId],
                    r.Kind switch { "event" => GraphEdgeKind.Subscribes, "shared-table" or "shared-database" => GraphEdgeKind.Reads, "package" or "depends-on" => GraphEdgeKind.DependsOn, _ => GraphEdgeKind.Calls },
                    r.Confidence, r.Via, r.Evidence.FirstOrDefault(), r.SourceRepositoryId, true)).ToList();
            var degree = edges.SelectMany(e => new[] { e.Source, e.Target }).GroupBy(x => x).ToDictionary(x => x.Key, x => x.Count());
            var nodes = repos.Select(r => new GraphNodeDto(nodeIdByRepo[r.Id], GraphKeys.Repository(r.Id), GraphNodeKind.Repository, r.Name, r.Id, r.Name,
                new Dictionary<string, string> { ["status"] = r.Status.ToString(), ["symbols"] = r.SymbolCount.ToString(), ["endpoints"] = r.Profile.EndpointCount.ToString() },
                degree.GetValueOrDefault(nodeIdByRepo[r.Id]))).ToList();
            if (!string.IsNullOrWhiteSpace(query.Search))
                nodes = nodes.Where(n => n.Name.Contains(query.Search, StringComparison.OrdinalIgnoreCase) || edges.Any(e => (e.Source == n.Id || e.Target == n.Id) && (e.Evidence?.Contains(query.Search, StringComparison.OrdinalIgnoreCase) ?? false))).ToList();
            var ids = nodes.Select(n => n.Id).ToHashSet();
            return new GraphDto(nodes, edges.Where(e => ids.Contains(e.Source) && ids.Contains(e.Target)).ToList());
        }

        var visibleEdges = g.Edges.Where(e => (g.ActorRepo(e) is not { } a || actor.CanAccessRepository(a)) && NodeVisible(g.Nodes[e.SourceNodeId]) && NodeVisible(g.Nodes[e.TargetNodeId])).ToList();
        if (repoFilter is not null)
            visibleEdges = visibleEdges.Where(e => g.ActorRepo(e) is { } a && repoFilter.Contains(a)).ToList();

        var nodeIds = new HashSet<Guid>(visibleEdges.SelectMany(e => new[] { e.SourceNodeId, e.TargetNodeId }));
        foreach (var n in g.Nodes.Values.Where(n => NodeVisible(n) && (repoFilter is null ? true : g.RepoOf(n) is { } r && repoFilter.Contains(r)))) nodeIds.Add(n.Id);
        if (query.Kinds is { Count: > 0 } kinds)
            nodeIds.RemoveWhere(id => g.Nodes[id].Kind != GraphNodeKind.Repository && !kinds.Contains(g.Nodes[id].Kind));
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var s = query.Search.Trim();
            var matches = nodeIds.Where(id => g.Nodes[id].Name.Contains(s, StringComparison.OrdinalIgnoreCase) || g.Nodes[id].Key.Contains(s, StringComparison.OrdinalIgnoreCase)).ToHashSet();
            var withNeighbors = new HashSet<Guid>(matches);
            foreach (var e in visibleEdges.Where(e => matches.Contains(e.SourceNodeId) || matches.Contains(e.TargetNodeId)))
            { withNeighbors.Add(e.SourceNodeId); withNeighbors.Add(e.TargetNodeId); }
            nodeIds.IntersectWith(withNeighbors);
        }

        var edgesKept = visibleEdges.Where(e => nodeIds.Contains(e.SourceNodeId) && nodeIds.Contains(e.TargetNodeId)).ToList();
        var deg = edgesKept.SelectMany(e => new[] { e.SourceNodeId, e.TargetNodeId }).GroupBy(x => x).ToDictionary(x => x.Key, x => x.Count());
        var maxNodes = Math.Clamp(query.MaxNodes, 10, 20000);
        if (nodeIds.Count > maxNodes)
        {
            nodeIds = nodeIds.OrderByDescending(id => g.Nodes[id].Kind == GraphNodeKind.Repository).ThenByDescending(id => deg.GetValueOrDefault(id))
                .Take(maxNodes).ToHashSet();
            edgesKept = edgesKept.Where(e => nodeIds.Contains(e.SourceNodeId) && nodeIds.Contains(e.TargetNodeId)).ToList();
            deg = edgesKept.SelectMany(e => new[] { e.SourceNodeId, e.TargetNodeId }).GroupBy(x => x).ToDictionary(x => x.Key, x => x.Count());
        }

        var touchers = g.Edges.GroupBy(e => e.TargetNodeId).ToDictionary(x => x.Key, x => x.Select(g.ActorRepo).Where(r => r is not null).Distinct().Count());
        var nodeDtos = nodeIds.Select(id => g.Nodes[id]).Select(n => new GraphNodeDto(n.Id, n.Key, n.Kind, GraphSnapshot.DisplayName(n), g.RepoOf(n),
            g.RepoOf(n) is { } r ? g.RepoName(r) : null, n.Metadata, deg.GetValueOrDefault(n.Id))).ToList();
        var edgeDtos = edgesKept.Select(e =>
        {
            var actorRepo = g.ActorRepo(e);
            var targetRepo = g.RepoOf(g.Nodes[e.TargetNodeId]);
            var cross = (actorRepo is not null && targetRepo is not null && actorRepo != targetRepo) || touchers.GetValueOrDefault(e.TargetNodeId) > 1;
            return new GraphEdgeDto(e.Id, e.SourceNodeId, e.TargetNodeId, e.Kind, e.Confidence, e.Evidence, e.EvidenceFilePath, e.ProducedByRepositoryId, cross);
        }).ToList();
        return new GraphDto(nodeDtos, edgeDtos);
    }

    internal static Guid DeterministicGuid(string s)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(s));
        return new Guid(hash.AsSpan(0, 16));
    }

    // ------------------------------------------------------------------ knowledge detail & list

    public async Task<KnowledgeDetailDto?> GetKnowledgeDetailAsync(ActorContext actor, Guid id, CancellationToken ct = default)
    {
        var e = await db.KnowledgeEntries.AsNoTracking().Include(x => x.Evidence).FirstOrDefaultAsync(x => x.Id == id && x.WorkspaceId == actor.WorkspaceId, ct);
        if (e is null || !actor.CanAccessRepository(e.RepositoryId)) return null;
        var repos = await AccessibleReposAsync(actor, ct);
        var names = repos.ToDictionary(r => r.Id, r => r.Name);
        var allowed = repos.Select(r => r.Id).ToList();

        var revisions = await db.KnowledgeRevisions.AsNoTracking().Where(r => r.KnowledgeEntryId == id).OrderByDescending(r => r.CreatedAt).Take(100).ToListAsync(ct);

        var relatedIds = new List<Guid>();
        if (e.Embedding is not null && e.EmbeddingModel is not null)
        {
            var sim = await Sql.ScoredAsync(dataSource,
                "SELECT k.id, 1 - (k.embedding <=> @v) AS r FROM knowledge_entries k WHERE k.workspace_id = @ws AND k.id <> @id AND k.embedding IS NOT NULL " +
                "AND k.embedding_model = @model AND vector_dims(k.embedding) = @dims AND k.status IN (0, 1, 2) ORDER BY k.embedding <=> @v LIMIT 6",
                [new("ws", actor.WorkspaceId), new("id", id), new("v", e.Embedding), new("model", e.EmbeddingModel), new("dims", e.Embedding.ToArray().Length)], ct);
            relatedIds.AddRange(sim.Where(s => s.Score >= 0.35).Select(s => s.Id));
        }
        var files = e.Evidence.Where(x => x.FilePath != null && x.RepositoryId != null).Select(x => x.RepositoryId + "|" + x.FilePath).Distinct().ToList();
        if (files.Count > 0)
        {
            var paths = e.Evidence.Where(x => x.FilePath != null).Select(x => x.FilePath!).Distinct().ToList();
            var candidates = await db.KnowledgeEvidence.AsNoTracking()
                .Where(x => x.KnowledgeEntryId != id && x.RepositoryId != null && x.FilePath != null && paths.Contains(x.FilePath))
                .Select(x => new { x.KnowledgeEntryId, x.RepositoryId, x.FilePath }).Take(200).ToListAsync(ct);
            relatedIds.AddRange(candidates.Where(x => files.Contains(x.RepositoryId + "|" + x.FilePath)).Select(x => x.KnowledgeEntryId).Distinct().Take(10));
        }
        relatedIds = relatedIds.Distinct().Take(10).ToList();
        var related = await db.KnowledgeEntries.AsNoTracking().Include(x => x.Evidence)
            .Where(x => relatedIds.Contains(x.Id) && x.WorkspaceId == actor.WorkspaceId && (x.RepositoryId == null || allowed.Contains(x.RepositoryId.Value)))
            .ToListAsync(ct);

        var conflicts = await db.KnowledgeConflicts.AsNoTracking().Where(c => c.WorkspaceId == actor.WorkspaceId && (c.KnowledgeEntryId == id || c.OtherEntryId == id))
            .OrderByDescending(c => c.CreatedAt).Take(50).ToListAsync(ct);
        var titleIds = conflicts.SelectMany(c => new[] { c.KnowledgeEntryId, c.OtherEntryId ?? Guid.Empty }).Distinct().ToList();
        var titles = await db.KnowledgeEntries.AsNoTracking().Where(x => titleIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Title, ct);
        var feedback = await db.KnowledgeFeedback.AsNoTracking().Where(f => f.WorkspaceId == actor.WorkspaceId && f.KnowledgeEntryId == id)
            .OrderByDescending(f => f.CreatedAt).Take(50).ToListAsync(ct);

        return new KnowledgeDetailDto(
            KnowledgeMapper.ToSummary(e, names),
            revisions.Select(KnowledgeMapper.ToDto).ToList(),
            relatedIds.Select(rid => related.FirstOrDefault(r => r.Id == rid)).Where(r => r is not null).Select(r => KnowledgeMapper.ToSummary(r!, names)).ToList(),
            conflicts.Select(c => KnowledgeMapper.ToDto(c, titles.GetValueOrDefault(c.KnowledgeEntryId), c.OtherEntryId is { } o ? titles.GetValueOrDefault(o) : null)).ToList(),
            feedback.Select(KnowledgeMapper.ToDto).ToList());
    }

    public async Task<PagedResult<KnowledgeSummaryDto>> ListKnowledgeAsync(ActorContext actor, string? query, IReadOnlyList<KnowledgeType>? types,
        IReadOnlyList<KnowledgeStatus>? statuses, Guid? repositoryId, int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var repos = await AccessibleReposAsync(actor, ct);
        var allowed = repos.Select(r => r.Id).ToList();
        var q = db.KnowledgeEntries.AsNoTracking().Where(e => e.WorkspaceId == actor.WorkspaceId && (e.RepositoryId == null || allowed.Contains(e.RepositoryId.Value)));
        if (types is { Count: > 0 }) q = q.Where(e => types.Contains(e.Type));
        if (statuses is { Count: > 0 }) q = q.Where(e => statuses.Contains(e.Status));
        else q = q.Where(e => e.Status != KnowledgeStatus.Merged && e.Status != KnowledgeStatus.Rejected);
        if (repositoryId is { } rid) q = q.Where(e => e.RepositoryId == rid);
        if (!string.IsNullOrWhiteSpace(query))
        {
            var term = query.Trim();
            var like = "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            q = Guid.TryParse(term, out var gid)
                ? q.Where(e => e.Id == gid)
                : q.Where(e => EF.Functions.ILike(e.Title, like) || EF.Property<NpgsqlTsVector>(e, "SearchVector").Matches(EF.Functions.WebSearchToTsQuery("english", term)));
        }
        var total = await q.CountAsync(ct);
        var items = await q.Include(e => e.Evidence).OrderByDescending(e => e.UpdatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var names = repos.ToDictionary(r => r.Id, r => r.Name);
        return new PagedResult<KnowledgeSummaryDto>(items.Select(e => KnowledgeMapper.ToSummary(e, names)).ToList(), total, page, pageSize);
    }
}
