using ContextColony.Domain.Enums;

namespace ContextColony.Domain.Entities;

/// <summary>
/// A node in the ecosystem knowledge graph. Nodes are identified by a workspace-unique Key
/// (e.g. "repo:{id}", "endpoint:GET /api/orders/{}", "table:orders", "package:npm:axios",
/// "topic:order-created", "external:stripe"). Cross-repository relationships emerge when
/// edges from different repositories meet at the same node key.
/// </summary>
public class GraphNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid? RepositoryId { get; set; } // owning repo, if any
    public GraphNodeKind Kind { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public Dictionary<string, string> Metadata { get; set; } = [];
    public Guid? SymbolId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class GraphEdge
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid SourceNodeId { get; set; }
    public Guid TargetNodeId { get; set; }
    public GraphEdgeKind Kind { get; set; }
    public double Confidence { get; set; } = 1.0;
    /// <summary>Repository whose indexing produced this edge (edges are replaced on re-index).</summary>
    public Guid? ProducedByRepositoryId { get; set; }
    public string? EvidenceFilePath { get; set; }
    public int? EvidenceLine { get; set; }
    public string? Evidence { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
