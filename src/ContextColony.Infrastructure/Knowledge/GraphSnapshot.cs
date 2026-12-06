using ContextColony.Application.Contracts;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Infrastructure.Knowledge;

/// <summary>
/// In-memory view of one workspace's knowledge graph with adjacency lookups.
/// <para>
/// How cross-repository relationships emerge: indexing never "links" repositories directly. Each repository
/// independently emits facts with canonical node keys (<c>endpoint:GET /api/orders</c>, <c>table:orders</c>,
/// <c>topic:order-created</c>). When repo A <i>exposes</i> an endpoint and repo B <i>consumes</i> the same key,
/// the two edges meet at one node — and the relationship "B calls A" falls out of a simple join.
/// The repository acting on an edge is <c>ProducedByRepositoryId</c> (falling back to the source node's repository).
/// </para>
/// </summary>
public sealed class GraphSnapshot
{
    public Dictionary<Guid, GraphNode> Nodes { get; }
    public List<GraphEdge> Edges { get; }
    public ILookup<Guid, GraphEdge> Incoming { get; }
    public ILookup<Guid, GraphEdge> Outgoing { get; }
    public Dictionary<Guid, Repository> Repositories { get; }
    private readonly Dictionary<string, Guid> _repoByName;

    public GraphSnapshot(IEnumerable<GraphNode> nodes, IEnumerable<GraphEdge> edges, IEnumerable<Repository> repositories)
    {
        Nodes = nodes.ToDictionary(n => n.Id);
        Edges = edges.Where(e => Nodes.ContainsKey(e.SourceNodeId) && Nodes.ContainsKey(e.TargetNodeId)).ToList();
        Incoming = Edges.ToLookup(e => e.TargetNodeId);
        Outgoing = Edges.ToLookup(e => e.SourceNodeId);
        Repositories = repositories.ToDictionary(r => r.Id);
        _repoByName = Repositories.Values.GroupBy(r => r.Name.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Id);
    }

    public static async Task<GraphSnapshot> LoadAsync(ColonyDbContext db, Guid workspaceId, CancellationToken ct)
    {
        var repos = await db.Repositories.AsNoTracking().Where(r => r.WorkspaceId == workspaceId).ToListAsync(ct);
        var nodes = await db.GraphNodes.AsNoTracking().Where(n => n.WorkspaceId == workspaceId).ToListAsync(ct);
        var edges = await db.GraphEdges.AsNoTracking().Where(e => e.WorkspaceId == workspaceId).ToListAsync(ct);
        return new GraphSnapshot(nodes, edges, repos);
    }

    public string RepoName(Guid? id) => id is { } r && Repositories.TryGetValue(r, out var repo) ? repo.Name : "?";

    /// <summary>Repository a node stands for (repository nodes, or service nodes named like a repository) or belongs to.</summary>
    public Guid? RepoOf(GraphNode n)
    {
        if (n.Kind == GraphNodeKind.Repository)
        {
            if (n.RepositoryId is { } id) return id;
            if (n.Key.StartsWith("repo:", StringComparison.Ordinal) && Guid.TryParse(n.Key[5..], out var g)) return g;
        }
        if (n.Kind == GraphNodeKind.Service && _repoByName.TryGetValue(n.Name.Trim().ToLowerInvariant(), out var byName)) return byName;
        return n.RepositoryId;
    }

    /// <summary>True when the node *is* a repository (as opposed to something owned by one).</summary>
    public bool IsRepositoryNode(GraphNode n) =>
        n.Kind == GraphNodeKind.Repository || (n.Kind == GraphNodeKind.Service && _repoByName.ContainsKey(n.Name.Trim().ToLowerInvariant()));

    /// <summary>The repository performing the edge's action.</summary>
    public Guid? ActorRepo(GraphEdge e) => e.ProducedByRepositoryId ?? (Nodes.TryGetValue(e.SourceNodeId, out var s) ? RepoOf(s) : null);

    public Guid? RepoNodeId(Guid repositoryId) =>
        Nodes.Values.FirstOrDefault(n => n.Kind == GraphNodeKind.Repository && RepoOf(n) == repositoryId)?.Id;

    public static string DisplayName(GraphNode n)
    {
        if (!string.IsNullOrWhiteSpace(n.Name)) return n.Name;
        var i = n.Key.IndexOf(':');
        return i >= 0 ? n.Key[(i + 1)..] : n.Key;
    }

    public string EvidenceOf(GraphEdge e)
    {
        var repo = RepoName(ActorRepo(e));
        return e.EvidenceFilePath is null ? repo : ColonyMarkdown.Provenance(repo, e.EvidenceFilePath, e.EvidenceLine);
    }

    // Edge-kind roles relative to a shared resource node.
    public static readonly GraphEdgeKind[] ProviderKinds = [GraphEdgeKind.Exposes, GraphEdgeKind.Publishes, GraphEdgeKind.Implements];
    public static readonly GraphEdgeKind[] ConsumerKinds = [GraphEdgeKind.Consumes, GraphEdgeKind.Calls, GraphEdgeKind.DependsOn, GraphEdgeKind.References, GraphEdgeKind.Subscribes];
    public static readonly GraphEdgeKind[] DataKinds = [GraphEdgeKind.Reads, GraphEdgeKind.Writes];
}

/// <summary>Derives repository → repository relationships from the graph (source repository depends on target).</summary>
public static class RelationshipBuilder
{
    private sealed class Agg
    {
        public readonly List<string> Vias = [];
        public readonly List<string> Evidence = [];
        public double Confidence;
    }

    public static List<RelationshipDto> Build(GraphSnapshot g)
    {
        var map = new Dictionary<(Guid, Guid, string), Agg>();
        void Add(Guid? src, Guid? tgt, string kind, string via, double conf, string? evidence)
        {
            if (src is not { } s || tgt is not { } t || s == t) return;
            if (!g.Repositories.ContainsKey(s) || !g.Repositories.ContainsKey(t)) return;
            if (!map.TryGetValue((s, t, kind), out var a)) map[(s, t, kind)] = a = new Agg();
            if (!a.Vias.Contains(via)) a.Vias.Add(via);
            if (evidence is not null && a.Evidence.Count < 6 && !a.Evidence.Contains(evidence)) a.Evidence.Add(evidence);
            a.Confidence = Math.Max(a.Confidence, conf);
        }

        var providedPackages = g.Repositories.Values
            .SelectMany(r => r.Profile.ProvidesPackages.Select(p => (Key: "package:" + p.Trim().ToLowerInvariant(), Repo: r.Id)))
            .ToLookup(x => x.Key, x => x.Repo);

        var schemaSize = SchemaSizes(g);
        Guid SchemaOwner(IEnumerable<Guid> definers, Guid? current) => PickSchemaOwner(g, schemaSize, definers, current);

        foreach (var node in g.Nodes.Values)
        {
            var incoming = g.Incoming[node.Id].ToList();
            if (incoming.Count == 0) continue;
            var name = GraphSnapshot.DisplayName(node);

            if (g.IsRepositoryNode(node))
            {
                var target = g.RepoOf(node);
                foreach (var e in incoming.Where(e => e.Kind is GraphEdgeKind.Calls or GraphEdgeKind.Consumes or GraphEdgeKind.DependsOn or GraphEdgeKind.References))
                    Add(g.ActorRepo(e), target, e.Kind == GraphEdgeKind.DependsOn ? "depends-on" : "calls", node.Kind == GraphNodeKind.Service ? $"service {name}" : "direct call", e.Confidence, g.EvidenceOf(e));
                continue;
            }

            switch (node.Kind)
            {
                case GraphNodeKind.Endpoint:
                case GraphNodeKind.Contract:
                case GraphNodeKind.Package:
                {
                    // "GET /" or "GET /{}" (an Express router mounted elsewhere, a root controller) exists in nearly
                    // every service; meeting on such a node says nothing about who calls whom.
                    if (node.Kind == GraphNodeKind.Endpoint && !HasLiteralRouteSegment(node.Key)) break;
                    var providers = incoming.Where(e => GraphSnapshot.ProviderKinds.Contains(e.Kind)).Select(g.ActorRepo).ToHashSet();
                    if (node.RepositoryId is { } owner) providers.Add(owner);
                    foreach (var p in providedPackages[node.Key]) providers.Add(p);
                    var kind = node.Kind == GraphNodeKind.Endpoint ? "calls" : "package";
                    var via = node.Kind == GraphNodeKind.Endpoint ? name : $"{node.Kind.ToString().ToLowerInvariant()} {name}";
                    foreach (var e in incoming.Where(e => GraphSnapshot.ConsumerKinds.Contains(e.Kind)))
                        foreach (var p in providers)
                            Add(g.ActorRepo(e), p, kind, via, e.Confidence, g.EvidenceOf(e));
                    break;
                }
                case GraphNodeKind.Topic:
                {
                    var publishers = incoming.Where(e => e.Kind == GraphEdgeKind.Publishes).ToList();
                    foreach (var sub in incoming.Where(e => e.Kind is GraphEdgeKind.Subscribes or GraphEdgeKind.Consumes))
                        foreach (var pub in publishers)
                            Add(g.ActorRepo(sub), g.ActorRepo(pub), "event", $"topic {name}", Math.Min(sub.Confidence, pub.Confidence), g.EvidenceOf(sub));
                    break;
                }
                case GraphNodeKind.Table:
                case GraphNodeKind.StoredProcedure:
                case GraphNodeKind.Database:
                {
                    var users = incoming.Where(e => GraphSnapshot.DataKinds.Contains(e.Kind) || e.Kind is GraphEdgeKind.Calls or GraphEdgeKind.DependsOn)
                        .GroupBy(g.ActorRepo).Where(x => x.Key is not null)
                        .Select(x => (Repo: x.Key!.Value, Writes: x.Any(e => e.Kind == GraphEdgeKind.Writes), Edge: x.First())).ToList();
                    var label = node.Kind switch { GraphNodeKind.Table => "table", GraphNodeKind.StoredProcedure => "stored procedure", _ => "database" };
                    var kindLabel = node.Kind == GraphNodeKind.Database ? "shared-database" : "shared-table";

                    // A repository that defines the object (CREATE TABLE / CREATE PROCEDURE) is its owner: everyone else
                    // using it depends on that repository, not on each other. Two apps reading the same table are not
                    // linked to one another, they are both linked to the schema.
                    var definitions = incoming.Where(e => e.Kind == GraphEdgeKind.Contains && g.ActorRepo(e) is not null).ToList();
                    if (definitions.Count > 0)
                    {
                        var owner = SchemaOwner(definitions.Select(e => g.ActorRepo(e)!.Value).Distinct(), node.RepositoryId);
                        foreach (var e in incoming.Where(e => e.Kind != GraphEdgeKind.Contains || g.ActorRepo(e) != owner))
                        {
                            if (!(GraphSnapshot.DataKinds.Contains(e.Kind) || e.Kind is GraphEdgeKind.Calls or GraphEdgeKind.DependsOn or GraphEdgeKind.Contains)) continue;
                            Add(g.ActorRepo(e), owner, kindLabel, $"{label} {name}", e.Confidence * 0.9, g.EvidenceOf(e));
                        }
                        break;
                    }

                    for (var i = 0; i < users.Count; i++)
                        for (var j = i + 1; j < users.Count; j++)
                        {
                            var (a, b) = (users[i], users[j]);
                            // the reader depends on the writer; otherwise order by name for a stable single relationship
                            if (a.Writes && !b.Writes) (a, b) = (b, a);
                            else if (a.Writes == b.Writes && string.CompareOrdinal(g.RepoName(a.Repo), g.RepoName(b.Repo)) > 0) (a, b) = (b, a);
                            Add(a.Repo, b.Repo, kindLabel, $"{label} {name}",
                                Math.Min(a.Edge.Confidence, b.Edge.Confidence) * 0.9, g.EvidenceOf(a.Edge));
                        }
                    break;
                }
            }
        }

        return map.Select(kv =>
            {
                var (s, t, kind) = kv.Key;
                var vias = kv.Value.Vias;
                var via = string.Join(", ", vias.Take(4)) + (vias.Count > 4 ? $" (+{vias.Count - 4} more)" : "");
                return new RelationshipDto(s, g.RepoName(s), t, g.RepoName(t), kind, via, Math.Round(Math.Clamp(kv.Value.Confidence, 0, 1), 2), kv.Value.Evidence);
            })
            .OrderBy(r => r.SourceRepositoryName).ThenBy(r => r.TargetRepositoryName).ThenBy(r => r.Kind).ToList();
    }

    /// <summary>True when an endpoint key (<c>endpoint:GET /api/{}</c>) has at least one non-placeholder path segment.</summary>
    public static bool HasLiteralRouteSegment(string endpointKey)
    {
        var slash = endpointKey.IndexOf('/');
        if (slash < 0) return false;
        return endpointKey[slash..].Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s => s != "{}" && s != "*");
    }

    /// <summary>How many tables and stored procedures each repository defines (Contains edges).</summary>
    public static Dictionary<Guid, int> SchemaSizes(GraphSnapshot g) =>
        g.Edges.Where(e => e.Kind == GraphEdgeKind.Contains && g.Nodes[e.TargetNodeId].Kind is GraphNodeKind.Table or GraphNodeKind.StoredProcedure)
            .GroupBy(g.ActorRepo).Where(x => x.Key is not null)
            .ToDictionary(x => x.Key!.Value, x => x.Select(e => e.TargetNodeId).Distinct().Count());

    /// <summary>
    /// Among several repositories that all define the same table, the one defining the most schema objects wins
    /// (a dedicated database project beats an app's setup script); then the current owner; then the name, for stability.
    /// </summary>
    public static Guid PickSchemaOwner(GraphSnapshot g, Dictionary<Guid, int> schemaSize, IEnumerable<Guid> definers, Guid? current) =>
        definers.OrderByDescending(r => schemaSize.GetValueOrDefault(r))
            .ThenByDescending(r => r == current)
            .ThenBy(r => g.RepoName(r), StringComparer.Ordinal)
            .First();
}
