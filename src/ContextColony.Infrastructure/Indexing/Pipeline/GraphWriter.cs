using System.Text.Json;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using Npgsql;
using NpgsqlTypes;

namespace ContextColony.Infrastructure.Indexing.Pipeline;

/// <summary>
/// Writes graph facts with set-based SQL (<c>unnest</c> + <c>ON CONFLICT</c>). Why raw SQL instead of EF:
/// nodes are shared by every repository in a workspace (that is how cross-repo links emerge), so two indexers
/// can race to create <c>endpoint:GET /api/orders</c>. An atomic upsert on the (workspace, key) unique index makes
/// that race harmless, and batching thousands of facts per round-trip keeps indexing fast.
/// Ownership rule: a node is owned by a repository (<c>repository_id</c>) when that repository Exposes or Contains it.
/// </summary>
public sealed class GraphWriter(NpgsqlDataSource dataSource)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed record NodeSpec(string Key, GraphNodeKind Kind, string Name, Guid? RepositoryId, Dictionary<string, string> Metadata);
    public sealed record EdgeSpec(string SourceKey, string TargetKey, GraphEdgeKind Kind, double Confidence, string? FilePath, int? Line, string? Evidence);

    /// <summary>Persists the facts of a batch of files (one transaction). Returns the number of edges written.</summary>
    public async Task<int> WriteFactsAsync(Guid workspaceId, Repository repo, IReadOnlyList<(string Path, GraphFact Fact)> facts, CancellationToken ct)
    {
        if (facts.Count == 0) return 0;
        var repoKey = GraphKeys.Repository(repo.Id);
        var nodes = new Dictionary<string, NodeSpec>(StringComparer.Ordinal)
        {
            [repoKey] = RepoNode(repo),
        };
        var edges = new List<EdgeSpec>();
        foreach (var (path, f) in facts)
        {
            if (string.IsNullOrWhiteSpace(f.TargetKey)) continue;
            var sourceKey = f.SourceKey ?? repoKey;
            if (f.SourceKey != null) AddNode(nodes, new NodeSpec(f.SourceKey, f.SourceKind, f.SourceName ?? f.SourceKey, null, []));
            var owned = f.SourceKey is null && f.Edge is GraphEdgeKind.Exposes or GraphEdgeKind.Contains;
            AddNode(nodes, new NodeSpec(f.TargetKey, f.TargetKind, string.IsNullOrWhiteSpace(f.TargetName) ? f.TargetKey : f.TargetName, owned ? repo.Id : null, f.TargetMetadata ?? []));
            if (sourceKey == f.TargetKey) continue;
            edges.Add(new EdgeSpec(sourceKey, f.TargetKey, f.Edge, Math.Clamp(f.Confidence, 0, 1), path, f.Line, Truncate(f.Evidence, 500)));
        }

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var ids = await UpsertNodesAsync(conn, tx, workspaceId, nodes.Values, ct);
        var written = await InsertEdgesAsync(conn, tx, workspaceId, repo.Id, edges, ids, ct);
        await tx.CommitAsync(ct);
        return written;
    }

    public static NodeSpec RepoNode(Repository repo) =>
        new(GraphKeys.Repository(repo.Id), GraphNodeKind.Repository, repo.Name, repo.Id, new() { ["provider"] = repo.Provider.ToString(), ["branch"] = repo.Branch });

    private static void AddNode(Dictionary<string, NodeSpec> nodes, NodeSpec node)
    {
        if (!nodes.TryGetValue(node.Key, out var existing)) { nodes[node.Key] = node with { Metadata = new(node.Metadata) }; return; }
        foreach (var (k, v) in node.Metadata) existing.Metadata.TryAdd(k, v);
        if (existing.RepositoryId is null && node.RepositoryId is not null)
            nodes[node.Key] = node with { Metadata = existing.Metadata };
    }

    public static async Task<Dictionary<string, Guid>> UpsertNodesAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid workspaceId, IEnumerable<NodeSpec> nodes, CancellationToken ct)
    {
        var list = nodes.ToList();
        var result = new Dictionary<string, Guid>(StringComparer.Ordinal);
        if (list.Count == 0) return result;
        // stable order avoids deadlocks between concurrent upserts of overlapping key sets
        list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        const string sql = """
            INSERT INTO graph_nodes AS g (id, workspace_id, repository_id, kind, key, name, metadata, created_at, updated_at)
            SELECT u.id, @ws, u.repo, u.kind, u.key, u.name, u.meta, now(), now()
            FROM unnest(@ids, @repos, @kinds, @keys, @names, @metas) AS u(id, repo, kind, key, name, meta)
            ON CONFLICT (workspace_id, key) DO UPDATE SET
                repository_id = COALESCE(EXCLUDED.repository_id, g.repository_id),
                name = CASE WHEN EXCLUDED.repository_id IS NOT NULL OR g.name = '' THEN EXCLUDED.name ELSE g.name END,
                kind = CASE WHEN EXCLUDED.repository_id IS NOT NULL THEN EXCLUDED.kind ELSE g.kind END,
                metadata = g.metadata || EXCLUDED.metadata,
                updated_at = now()
            RETURNING id, key
            """;
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("ws", workspaceId));
        cmd.Parameters.Add(new NpgsqlParameter<Guid[]>("ids", list.Select(_ => Guid.NewGuid()).ToArray()));
        cmd.Parameters.Add(new NpgsqlParameter("repos", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = list.Select(n => n.RepositoryId.HasValue ? (object)n.RepositoryId.Value : DBNull.Value).ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter<int[]>("kinds", list.Select(n => (int)n.Kind).ToArray()));
        cmd.Parameters.Add(new NpgsqlParameter<string[]>("keys", list.Select(n => n.Key).ToArray()));
        cmd.Parameters.Add(new NpgsqlParameter<string[]>("names", list.Select(n => Truncate(n.Name, 500) ?? n.Key).ToArray()));
        cmd.Parameters.Add(new NpgsqlParameter("metas", NpgsqlDbType.Array | NpgsqlDbType.Jsonb) { Value = list.Select(n => JsonSerializer.Serialize(n.Metadata, Json)).ToArray() });
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result[reader.GetString(1)] = reader.GetGuid(0);
        return result;
    }

    public static async Task<int> InsertEdgesAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid workspaceId, Guid? producedBy, IEnumerable<EdgeSpec> edges, Dictionary<string, Guid> ids, CancellationToken ct)
    {
        // one row per (source, target, kind) — mirrors the unique index
        var rows = edges
            .Where(e => ids.ContainsKey(e.SourceKey) && ids.ContainsKey(e.TargetKey) && ids[e.SourceKey] != ids[e.TargetKey])
            .GroupBy(e => (S: ids[e.SourceKey], T: ids[e.TargetKey], e.Kind))
            .Select(g => (g.Key, Edge: g.OrderByDescending(x => x.Confidence).First()))
            .ToList();
        if (rows.Count == 0) return 0;
        const string sql = """
            INSERT INTO graph_edges AS e (id, workspace_id, source_node_id, target_node_id, kind, confidence, produced_by_repository_id, evidence_file_path, evidence_line, evidence, created_at)
            SELECT u.id, @ws, u.s, u.t, u.k, u.c, @repo, u.f, u.l, u.ev, now()
            FROM unnest(@ids, @s, @t, @k, @c, @f, @l, @ev) AS u(id, s, t, k, c, f, l, ev)
            ON CONFLICT (source_node_id, target_node_id, kind, produced_by_repository_id)
            DO UPDATE SET confidence = GREATEST(e.confidence, EXCLUDED.confidence)
            """;
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("ws", workspaceId));
        cmd.Parameters.Add(new NpgsqlParameter("repo", NpgsqlDbType.Uuid) { Value = producedBy.HasValue ? producedBy.Value : DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter<Guid[]>("ids", rows.Select(_ => Guid.NewGuid()).ToArray()));
        cmd.Parameters.Add(new NpgsqlParameter<Guid[]>("s", rows.Select(r => r.Key.S).ToArray()));
        cmd.Parameters.Add(new NpgsqlParameter<Guid[]>("t", rows.Select(r => r.Key.T).ToArray()));
        cmd.Parameters.Add(new NpgsqlParameter<int[]>("k", rows.Select(r => (int)r.Key.Kind).ToArray()));
        cmd.Parameters.Add(new NpgsqlParameter<double[]>("c", rows.Select(r => r.Edge.Confidence).ToArray()));
        cmd.Parameters.Add(new NpgsqlParameter("f", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(r => (object?)r.Edge.FilePath ?? DBNull.Value).ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter("l", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = rows.Select(r => r.Edge.Line.HasValue ? (object)r.Edge.Line.Value : DBNull.Value).ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter("ev", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(r => (object?)r.Edge.Evidence ?? DBNull.Value).ToArray() });
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Deletes edges this repository produced: all of them (full index) or those whose evidence is in <paramref name="paths"/> (incremental).</summary>
    public async Task<int> DeleteRepositoryEdgesAsync(Guid workspaceId, Guid repositoryId, IReadOnlyCollection<string>? paths, CancellationToken ct)
    {
        if (paths is { Count: 0 }) return 0;
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = paths is null
            ? new NpgsqlCommand("DELETE FROM graph_edges WHERE workspace_id = @ws AND produced_by_repository_id = @repo", conn)
            : new NpgsqlCommand("DELETE FROM graph_edges WHERE workspace_id = @ws AND produced_by_repository_id = @repo AND evidence_file_path = ANY(@paths)", conn);
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("ws", workspaceId));
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("repo", repositoryId));
        if (paths != null) cmd.Parameters.Add(new NpgsqlParameter<string[]>("paths", paths.ToArray()));
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Makes sure the repository node exists even for repositories without any facts.</summary>
    public async Task EnsureRepositoryNodeAsync(Repository repo, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await UpsertNodesAsync(conn, null, repo.WorkspaceId, [RepoNode(repo)], ct);
    }

    /// <summary>
    /// Post-index hygiene: drop ownership of nodes this repository no longer exposes/contains, and delete orphan nodes.
    /// Only nodes untouched since <paramref name="cutoff"/> are deleted, so a concurrent indexer's freshly upserted
    /// nodes (whose edges are being written in the same instant) are never removed from under it.
    /// </summary>
    public async Task CleanupAsync(Guid workspaceId, Guid repositoryId, DateTimeOffset cutoff, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using (var cmd = new NpgsqlCommand("""
            UPDATE graph_nodes n SET repository_id = NULL
            WHERE n.workspace_id = @ws AND n.repository_id = @repo AND n.kind <> 0
              AND NOT EXISTS (SELECT 1 FROM graph_edges e WHERE e.target_node_id = n.id AND e.produced_by_repository_id = @repo AND e.kind IN (0, 2))
            """, conn))
        {
            cmd.Parameters.Add(new NpgsqlParameter<Guid>("ws", workspaceId));
            cmd.Parameters.Add(new NpgsqlParameter<Guid>("repo", repositoryId));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        // Tables/procedures defined by several repositories (a schema project plus an app's setup script) end up owned
        // by whichever indexer wrote last. Settle them the way RelationshipBuilder.PickSchemaOwner does: the repository
        // defining the most schema objects, then the current owner, then the name.
        await using (var cmd = new NpgsqlCommand("""
            WITH defs AS (
                SELECT DISTINCT e.target_node_id AS node, e.produced_by_repository_id AS repo
                FROM graph_edges e JOIN graph_nodes t ON t.id = e.target_node_id
                WHERE e.workspace_id = @ws AND e.kind = 0 AND t.kind IN (4, 5) AND e.produced_by_repository_id IS NOT NULL),
            size AS (SELECT repo, count(*) AS c FROM defs GROUP BY repo),
            contested AS (SELECT node FROM defs GROUP BY node HAVING count(*) > 1),
            best AS (
                SELECT DISTINCT ON (d.node) d.node, d.repo
                FROM defs d JOIN contested USING (node) JOIN size s ON s.repo = d.repo
                JOIN repositories r ON r.id = d.repo JOIN graph_nodes t ON t.id = d.node
                ORDER BY d.node, s.c DESC, (d.repo = t.repository_id) DESC, r.name COLLATE "C")
            UPDATE graph_nodes n SET repository_id = b.repo
            FROM best b WHERE n.id = b.node AND n.repository_id IS DISTINCT FROM b.repo
            """, conn))
        {
            cmd.Parameters.Add(new NpgsqlParameter<Guid>("ws", workspaceId));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var cmd = new NpgsqlCommand("""
            DELETE FROM graph_nodes n
            WHERE n.workspace_id = @ws AND n.kind <> 0 AND n.updated_at < @cutoff
              AND NOT EXISTS (SELECT 1 FROM graph_edges e WHERE e.source_node_id = n.id OR e.target_node_id = n.id)
            """, conn))
        {
            cmd.Parameters.Add(new NpgsqlParameter<Guid>("ws", workspaceId));
            cmd.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("cutoff", cutoff));
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<int> CountRepositoryEdgesAsync(Guid workspaceId, Guid repositoryId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM graph_edges WHERE workspace_id = @ws AND produced_by_repository_id = @repo", conn);
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("ws", workspaceId));
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("repo", repositoryId));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    private static string? Truncate(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
