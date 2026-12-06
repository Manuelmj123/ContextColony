using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Knowledge;

namespace ContextColony.Tests.Knowledge;

/// <summary>Repository → repository relationships derived from shared graph nodes.</summary>
public class RelationshipBuilderTests
{
    private sealed class World
    {
        public readonly List<Repository> Repos = [];
        public readonly Dictionary<string, GraphNode> Nodes = [];
        public readonly List<GraphEdge> Edges = [];

        public Repository Repo(string name)
        {
            var r = new Repository { Name = name };
            Repos.Add(r);
            Node($"repo:{r.Id}", GraphNodeKind.Repository, r.Id);
            return r;
        }

        public GraphNode Node(string key, GraphNodeKind kind, Guid? owner = null)
        {
            if (!Nodes.TryGetValue(key, out var n))
                Nodes[key] = n = new GraphNode { Key = key, Kind = kind, Name = key[(key.IndexOf(':') + 1)..], RepositoryId = owner };
            return n;
        }

        public void Edge(Repository from, GraphEdgeKind kind, string key, GraphNodeKind nodeKind) =>
            Edges.Add(new GraphEdge { SourceNodeId = Nodes[$"repo:{from.Id}"].Id, TargetNodeId = Node(key, nodeKind).Id, Kind = kind, ProducedByRepositoryId = from.Id, Confidence = 0.9 });

        public List<Application.Contracts.RelationshipDto> Build() => RelationshipBuilder.Build(new GraphSnapshot(Nodes.Values, Edges, Repos));
    }

    [Fact]
    public void Apps_sharing_a_table_link_to_the_schema_repository_not_to_each_other()
    {
        var w = new World();
        var db = w.Repo("shop-db");
        var api = w.Repo("shop-api");
        var pos = w.Repo("shop-pos");
        foreach (var t in new[] { "orders", "customers", "invoices" }) w.Edge(db, GraphEdgeKind.Contains, $"table:{t}", GraphNodeKind.Table);
        // the POS ships its own setup script that also creates orders + customers
        w.Edge(pos, GraphEdgeKind.Contains, "table:orders", GraphNodeKind.Table);
        w.Edge(pos, GraphEdgeKind.Contains, "table:customers", GraphNodeKind.Table);
        w.Nodes["table:orders"].RepositoryId = pos.Id; // last writer won during indexing
        w.Edge(api, GraphEdgeKind.Reads, "table:orders", GraphNodeKind.Table);
        w.Edge(api, GraphEdgeKind.Reads, "table:customers", GraphNodeKind.Table);
        w.Edge(pos, GraphEdgeKind.Writes, "table:orders", GraphNodeKind.Table);
        w.Edge(db, GraphEdgeKind.Reads, "table:orders", GraphNodeKind.Table); // a stored procedure in the schema repo

        var rels = w.Build();

        Assert.Contains(rels, r => r.SourceRepositoryName == "shop-api" && r.TargetRepositoryName == "shop-db");
        Assert.Contains(rels, r => r.SourceRepositoryName == "shop-pos" && r.TargetRepositoryName == "shop-db");
        Assert.DoesNotContain(rels, r => r.SourceRepositoryName == "shop-api" && r.TargetRepositoryName == "shop-pos");
        Assert.DoesNotContain(rels, r => r.TargetRepositoryName == "shop-pos");
        Assert.DoesNotContain(rels, r => r.SourceRepositoryName == "shop-db");
    }

    [Fact]
    public void Without_a_defining_repository_shared_table_users_are_still_linked()
    {
        var w = new World();
        var writer = w.Repo("billing");
        var reader = w.Repo("reports");
        w.Edge(writer, GraphEdgeKind.Writes, "table:invoices", GraphNodeKind.Table);
        w.Edge(reader, GraphEdgeKind.Reads, "table:invoices", GraphNodeKind.Table);

        var rel = Assert.Single(w.Build());
        Assert.Equal(("reports", "billing", "shared-table"), (rel.SourceRepositoryName, rel.TargetRepositoryName, rel.Kind));
    }

    [Fact]
    public void Placeholder_only_routes_do_not_link_services()
    {
        var w = new World();
        var api = w.Repo("api");
        var pos = w.Repo("pos");
        var app = w.Repo("app");
        foreach (var key in new[] { "endpoint:GET /", "endpoint:GET /{}" })
        {
            w.Edge(api, GraphEdgeKind.Exposes, key, GraphNodeKind.Endpoint);
            w.Edge(pos, GraphEdgeKind.Exposes, key, GraphNodeKind.Endpoint);
            w.Edge(app, GraphEdgeKind.Consumes, key, GraphNodeKind.Endpoint);
        }
        w.Edge(api, GraphEdgeKind.Exposes, "endpoint:GET /api/orders", GraphNodeKind.Endpoint);
        w.Edge(app, GraphEdgeKind.Consumes, "endpoint:GET /api/orders", GraphNodeKind.Endpoint);

        var rel = Assert.Single(w.Build());
        Assert.Equal(("app", "api", "GET /api/orders"), (rel.SourceRepositoryName, rel.TargetRepositoryName, rel.Via));
    }

    [Theory]
    [InlineData("endpoint:GET /", false)]
    [InlineData("endpoint:GET /{}", false)]
    [InlineData("endpoint:ANY /{}/{}", false)]
    [InlineData("endpoint:GET /api", true)]
    [InlineData("endpoint:POST /orders/{}/cancel", true)]
    public void Literal_route_segment_detection(string key, bool expected) =>
        Assert.Equal(expected, RelationshipBuilder.HasLiteralRouteSegment(key));
}
