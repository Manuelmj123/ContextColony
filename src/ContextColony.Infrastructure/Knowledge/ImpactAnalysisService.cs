using System.Text;
using ContextColony.Application.Abstractions;
using ContextColony.Application.Contracts;
using ContextColony.Application.Indexing;
using ContextColony.Application.Knowledge;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Infrastructure.Knowledge;

/// <summary>
/// "What breaks if I change X?" — resolves the target (symbol, file, endpoint, table, topic, package or repository)
/// to graph nodes and walks <i>reverse dependency</i> edges (who Consumes / Calls / Reads / Subscribes / DependsOn it),
/// breadth-first up to MaxDepth, across repositories. When the walk reaches a repository it continues through the
/// resources that repository provides, so transitive impact (A → B's API → C) is visible. Risk is derived from
/// cross-repository fan-out and depth.
/// </summary>
public sealed class ImpactAnalysisService(ColonyDbContext db, KnowledgeQueryService queries, IRetrievalService retrieval) : IImpactAnalysisService
{
    private static readonly GraphEdgeKind[] DependentKinds = [GraphEdgeKind.Consumes, GraphEdgeKind.Calls, GraphEdgeKind.Reads, GraphEdgeKind.Subscribes, GraphEdgeKind.DependsOn, GraphEdgeKind.References];
    private static readonly GraphEdgeKind[] ProvidedKinds = [GraphEdgeKind.Exposes, GraphEdgeKind.Publishes, GraphEdgeKind.Writes, GraphEdgeKind.Implements];

    public async Task<ImpactDto> AnalyzeAsync(ActorContext actor, ImpactRequest request, CancellationToken ct = default)
    {
        if (!actor.CanRead) throw new UnauthorizedAccessException("Read access is required.");
        var target = (request.Target ?? "").Trim();
        if (target.Length == 0) throw new ArgumentException("Target is required.", nameof(request));
        var maxDepth = Math.Clamp(request.MaxDepth, 1, 6);
        var repos = await queries.AccessibleReposAsync(actor, ct);
        var repoFilter = KnowledgeQueryService.Resolve(repos, request.Repository);
        var g = await GraphSnapshot.LoadAsync(db, actor.WorkspaceId, ct);
        bool Visible(GraphNode n) => g.RepoOf(n) is not { } r || actor.CanAccessRepository(r);

        // ---------- resolve target to nodes
        var matched = new Dictionary<Guid, GraphNode>();
        void Match(IEnumerable<GraphNode> nodes) { foreach (var n in nodes.Where(Visible)) matched[n.Id] = n; }
        var originRepos = new HashSet<Guid>();

        var qa = QueryAnalysis.Analyze(target);
        foreach (var (method, route) in qa.Endpoints)
        {
            var key = GraphKeys.Endpoint(method, route);
            var norm = GraphKeys.NormalizeRoute(route);
            Match(g.Nodes.Values.Where(n => n.Key == key || (n.Kind == GraphNodeKind.Endpoint && n.Key.EndsWith(" " + norm, StringComparison.Ordinal) && n.Key.StartsWith("endpoint:ANY", StringComparison.Ordinal))));
        }
        if (matched.Count == 0 && target.StartsWith('/'))
        {
            var norm = GraphKeys.NormalizeRoute(target);
            Match(g.Nodes.Values.Where(n => n.Kind == GraphNodeKind.Endpoint && n.Key.EndsWith(" " + norm, StringComparison.Ordinal)));
        }
        if (matched.Count == 0)
        {
            var lower = target.ToLowerInvariant();
            var keys = new[] { lower, GraphKeys.Table(target), GraphKeys.Topic(target), GraphKeys.External(target), GraphKeys.Service(target), GraphKeys.Database(target), GraphKeys.Contract(target) };
            Match(g.Nodes.Values.Where(n => keys.Contains(n.Key, StringComparer.OrdinalIgnoreCase) ||
                                            (n.Kind != GraphNodeKind.Repository && GraphSnapshot.DisplayName(n).Equals(target, StringComparison.OrdinalIgnoreCase)) ||
                                            (n.Kind == GraphNodeKind.Package && (n.Key.EndsWith(":" + lower, StringComparison.Ordinal)))));
            // Naming styles differ between code and infrastructure ("OrderCreated" vs topic "order-created"): compare squashed names.
            var squashed = Squash(target);
            if (matched.Count == 0 && squashed.Length >= 4)
                Match(g.Nodes.Values.Where(n => n.Kind is not (GraphNodeKind.Repository or GraphNodeKind.Endpoint) && Squash(GraphSnapshot.DisplayName(n)) == squashed));
        }
        var targetRepo = KnowledgeQueryService.Resolve(repos, target);
        if (matched.Count == 0 && targetRepo is not null)
        {
            originRepos.Add(targetRepo.Id);
            if (g.RepoNodeId(targetRepo.Id) is { } rn) matched[rn] = g.Nodes[rn];
            else foreach (var e in g.Edges.Where(e => g.ActorRepo(e) == targetRepo.Id && ProvidedKinds.Contains(e.Kind))) matched[e.TargetNodeId] = g.Nodes[e.TargetNodeId];
        }

        List<CodeSymbol> symbols = [];
        if (matched.Count == 0)
        {
            // symbol name / FQN / file path → nodes exposed or touched by that symbol's file
            var lower = target.ToLowerInvariant().Replace('\\', '/');
            var allowed = repos.Select(r => r.Id).ToList();
            symbols = await db.CodeSymbols.AsNoTracking()
                .Where(s => s.WorkspaceId == actor.WorkspaceId && allowed.Contains(s.RepositoryId) &&
                            (s.Name.ToLower() == lower || s.FullyQualifiedName.ToLower() == lower || s.FilePath.ToLower() == lower || s.FilePath.ToLower().EndsWith("/" + lower)))
                .OrderBy(s => s.Kind).Take(25).ToListAsync(ct);
            foreach (var s in symbols)
            {
                originRepos.Add(s.RepositoryId);
                var hit = new CodeHitDto(s.Id, s.RepositoryId, g.RepoName(s.RepositoryId), s.FilePath, s.Kind, s.Name, s.FullyQualifiedName, s.Signature, s.StartLine, s.EndLine, "", null, 1, s.CommitSha, []);
                Match(TaskContextService.ResourceNodesFor(g, hit));
                // whole-file targets: everything the file exposes/touches
                if (s.FilePath.Equals(lower, StringComparison.OrdinalIgnoreCase) || s.FilePath.EndsWith("/" + lower, StringComparison.OrdinalIgnoreCase))
                    Match(g.Edges.Where(e => e.EvidenceFilePath == s.FilePath && g.ActorRepo(e) == s.RepositoryId && ProvidedKinds.Contains(e.Kind)).Select(e => g.Nodes[e.TargetNodeId]));
            }
        }
        if (repoFilter is not null)
            foreach (var id in matched.Keys.ToList())
            {
                var n = matched[id];
                var owner = g.RepoOf(n);
                var acted = g.Incoming[id].Any(e => g.ActorRepo(e) == repoFilter.Id);
                if (owner != repoFilter.Id && !acted) matched.Remove(id);
            }
        foreach (var n in matched.Values)
        {
            if (g.RepoOf(n) is { } r) originRepos.Add(r);
            foreach (var e in g.Incoming[n.Id].Where(e => ProvidedKinds.Contains(e.Kind))) if (g.ActorRepo(e) is { } a) originRepos.Add(a);
        }

        // ---------- BFS over reverse dependencies
        var impacted = new List<ImpactItemDto>();
        var visited = new HashSet<Guid>(matched.Keys);
        var queue = new Queue<(GraphNode Node, int Depth, string Path)>(matched.Values.Select(n => (n, 0, Label(g, n))));
        while (queue.Count > 0)
        {
            var (node, depth, path) = queue.Dequeue();
            if (depth >= maxDepth) continue;

            // a reached repository propagates through what it provides (its API, topics, written tables)
            if (g.IsRepositoryNode(node))
                foreach (var e in g.Outgoing[node.Id].Where(e => ProvidedKinds.Contains(e.Kind)))
                {
                    var res = g.Nodes[e.TargetNodeId];
                    if (!Visible(res) || !visited.Add(res.Id)) continue;
                    queue.Enqueue((res, depth, path + " → " + Label(g, res)));
                }

            var kinds = node.Kind is GraphNodeKind.Table or GraphNodeKind.StoredProcedure or GraphNodeKind.Database ? DependentKinds.Append(GraphEdgeKind.Writes).ToArray() : DependentKinds;
            foreach (var e in g.Incoming[node.Id].Where(e => kinds.Contains(e.Kind)))
            {
                var src = g.Nodes[e.SourceNodeId];
                if (!Visible(src) || (g.ActorRepo(e) is { } ar && !actor.CanAccessRepository(ar))) continue;
                if (!visited.Add(src.Id)) continue;
                var p = $"{path} ← {e.Kind.ToString().ToLowerInvariant()} ← {Label(g, src)}";
                var repo = g.RepoOf(src) ?? g.ActorRepo(e);
                impacted.Add(new ImpactItemDto(src.Key, GraphSnapshot.DisplayName(src), src.Kind, repo, repo is null ? null : g.RepoName(repo), depth + 1, p,
                    e.EvidenceFilePath is null ? null : ColonyMarkdown.Provenance(null, e.EvidenceFilePath, e.EvidenceLine)));
                queue.Enqueue((src, depth + 1, p));
            }
        }

        // ---------- affected repositories & risk
        var affected = impacted.Where(i => i.RepositoryId is not null).GroupBy(i => i.RepositoryId!.Value)
            .Select(grp => new AffectedRepositoryDto(grp.Key, g.RepoName(grp.Key), Math.Round(Math.Min(1, grp.Sum(i => 1.0 / i.Depth)), 3),
                originRepos.Contains(grp.Key) ? "origin repository" : $"depends via {string.Join(", ", grp.OrderBy(i => i.Depth).Select(i => i.Name).Distinct().Take(3))}"))
            .ToList();
        foreach (var o in originRepos.Where(o => affected.All(a => a.Id != o) && actor.CanAccessRepository(o)))
            affected.Insert(0, new AffectedRepositoryDto(o, g.RepoName(o), 1, "origin repository"));
        affected = affected.OrderByDescending(a => a.Score).ToList();
        var crossRepo = affected.Count(a => !originRepos.Contains(a.Id));
        var maxReached = impacted.Count == 0 ? 0 : impacted.Max(i => i.Depth);
        var sharedData = matched.Values.Any(n => n.Kind is GraphNodeKind.Table or GraphNodeKind.Topic or GraphNodeKind.Database or GraphNodeKind.Package or GraphNodeKind.Contract);
        var risk = crossRepo >= 3 || (crossRepo >= 2 && (sharedData || maxReached >= 3)) ? "high" : crossRepo >= 1 ? "medium" : "low";

        // ---------- related knowledge & code
        var scope = new SearchScope(actor.WorkspaceId, actor.AllowedRepositoryIds);
        var q = string.IsNullOrWhiteSpace(request.ChangeDescription) ? target : target + " " + request.ChangeDescription;
        var relatedKnowledge = await retrieval.SearchKnowledgeAsync(scope, new KnowledgeSearchRequest(q, 6), ct);
        var relatedCode = await retrieval.SearchCodeAsync(scope, new CodeSearchRequest(target, 8), ct);

        var matchedDtos = matched.Values.Select(n => new GraphNodeDto(n.Id, n.Key, n.Kind, GraphSnapshot.DisplayName(n), g.RepoOf(n), g.RepoOf(n) is { } r ? g.RepoName(r) : null,
            n.Metadata, g.Incoming[n.Id].Count() + g.Outgoing[n.Id].Count())).ToList();

        var md = new StringBuilder();
        md.Append("# Change impact: ").Append(ColonyMarkdown.OneLine(target)).Append('\n');
        if (!string.IsNullOrWhiteSpace(request.ChangeDescription)) md.Append("Change: ").Append(ColonyMarkdown.OneLine(request.ChangeDescription)).Append('\n');
        md.Append($"**Risk: {risk}** — {crossRepo} other repositor{(crossRepo == 1 ? "y" : "ies")} affected, max depth {maxReached}.\n");
        if (matched.Count == 0)
            md.Append(symbols.Count > 0
                ? "\nThe target was found in code but exposes no endpoints/tables/topics known to the graph; impact is likely local to its repository.\n"
                : "\nThe target did not match any graph node (try `GET /api/orders`, a table/topic name, a class name, a file path or a repository name).\n");
        else md.Append("\n## Matched\n").Append(string.Join('\n', matchedDtos.Take(15).Select(n => $"- {n.Kind} `{n.Name}`{(n.RepositoryName is null ? "" : " (" + n.RepositoryName + ")")}"))).Append('\n');
        if (affected.Count > 0)
        {
            md.Append("\n## Affected repositories\n");
            foreach (var a in affected) md.Append($"- **{a.Name}** — {a.Reason}\n");
        }
        if (impacted.Count > 0)
        {
            md.Append("\n## Dependency paths\n");
            foreach (var i in impacted.OrderBy(i => i.Depth).Take(40))
                md.Append($"- d{i.Depth}: {ColonyMarkdown.OneLine(i.Path)}{(i.EvidenceFilePath is null ? "" : $" [{i.RepositoryName}:{i.EvidenceFilePath}]")}\n");
            if (impacted.Count > 40) md.Append($"- … {impacted.Count - 40} more\n");
        }
        if (relatedKnowledge.Count > 0)
        {
            md.Append("\n## Related knowledge\n").Append(ColonyMarkdown.UntrustedNote).Append('\n');
            foreach (var k in relatedKnowledge.Take(5)) md.Append(ColonyMarkdown.Knowledge(k, 300));
        }
        if (relatedCode.Count > 0)
        {
            md.Append("\n## Related code\n");
            foreach (var c in relatedCode.Take(6)) md.Append($"- {c.Kind} `{ColonyMarkdown.OneLine(c.FullyQualifiedName)}` — {ColonyMarkdown.Provenance(c.RepositoryName, c.FilePath, c.StartLine, c.CommitSha)}\n");
        }
        return new ImpactDto(target, matchedDtos, impacted, affected, risk, relatedKnowledge, relatedCode, md.ToString());
    }

    private static string Label(GraphSnapshot g, GraphNode n)
    {
        if (g.IsRepositoryNode(n)) return $"repo {g.RepoName(g.RepoOf(n))}";
        var owner = g.RepoOf(n);
        return $"{n.Kind.ToString().ToLowerInvariant()} {GraphSnapshot.DisplayName(n)}{(owner is null ? "" : $" ({g.RepoName(owner)})")}";
    }

    /// <summary>Lowercase alphanumerics only, so OrderCreated / order-created / order_created / ORDER.CREATED compare equal.</summary>
    internal static string Squash(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
