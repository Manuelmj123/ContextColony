using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ContextColony.Infrastructure.Indexing.Pipeline;

/// <summary>
/// Second-pass, workspace-wide linker. Exact key matches already connect repositories through shared graph nodes;
/// this step adds explicit repository→repository edges for the cases exact keys miss, plus the exact ones so a
/// repository-level view needs no traversal:
/// <list type="bullet">
/// <item>HTTP: consumer route equals a provider route (exact, or one side's method is ANY), or the consumer route has
/// an extra base path / gateway prefix (suffix match on ≥ 2 segments, <c>{}</c> matches any segment) → <c>Calls</c>.</item>
/// <item>Packages: a repository depends on a package another repository provides (<c>ProvidesPackages</c>) → <c>DependsOn</c>.</item>
/// <item>Messaging: publisher and subscriber of the same topic (names compared loosely: <c>OrderCreated</c> ≈ <c>order-created</c> ≈ <c>orders.order_created</c>) → <c>Publishes</c>.</item>
/// <item>Services: a reference to service host <c>orders-api</c> (compose/k8s/URLs) matching a repository name → <c>Calls</c>.</item>
/// </list>
/// Idempotent: every edge it writes carries evidence starting with <c>resolver:</c>; all of them are deleted and
/// recomputed on each run, inside one transaction, so readers never see a half-resolved graph.
/// </summary>
public sealed partial class CrossRepositoryResolver(ColonyDbContext db, NpgsqlDataSource dataSource)
{
    public const string EvidencePrefix = "resolver:";

    private sealed record Ref(Guid Repo, GraphEdgeKind Edge, GraphNodeKind NodeKind, string Key, string Name, string? File, int? Line);

    public sealed record ResolvedLink(Guid SourceRepo, Guid TargetRepo, GraphEdgeKind Kind, double Confidence, string Evidence);

    public async Task<int> ResolveAsync(Guid workspaceId, CancellationToken ct)
    {
        var repos = await db.Repositories.AsNoTracking().Where(r => r.WorkspaceId == workspaceId).ToListAsync(ct);
        if (repos.Count < 2)
        {
            await ReplaceAsync(workspaceId, repos, [], ct);
            return 0;
        }
        var refs = await LoadRefsAsync(workspaceId, ct);
        var links = Compute(repos, refs);
        await ReplaceAsync(workspaceId, repos, links, ct);
        return links.Count;
    }

    private async Task<List<Ref>> LoadRefsAsync(Guid workspaceId, CancellationToken ct)
    {
        const string sql = """
            SELECT e.produced_by_repository_id, e.kind, n.kind, n.key, n.name, e.evidence_file_path, e.evidence_line
            FROM graph_edges e JOIN graph_nodes n ON n.id = e.target_node_id
            WHERE e.workspace_id = @ws AND e.produced_by_repository_id IS NOT NULL
              AND (e.evidence IS NULL OR e.evidence NOT LIKE 'resolver:%')
              AND (n.kind IN (2, 6, 8) OR (n.kind = 1 AND e.kind IN (1, 8, 10)))
            """;
        var list = new List<Ref>();
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("ws", workspaceId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new Ref(r.GetGuid(0), (GraphEdgeKind)r.GetInt32(1), (GraphNodeKind)r.GetInt32(2), r.GetString(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetInt32(6)));
        return list;
    }

    /// <summary>Pure matching logic (unit-testable without a database).</summary>
    public static List<ResolvedLink> Compute(IReadOnlyList<Repository> repos, IEnumerable<(Guid Repo, GraphEdgeKind Edge, GraphNodeKind NodeKind, string Key, string Name)> refs) =>
        Compute(repos, refs.Select(x => new Ref(x.Repo, x.Edge, x.NodeKind, x.Key, x.Name, null, null)).ToList());

    private static List<ResolvedLink> Compute(IReadOnlyList<Repository> repos, List<Ref> refs)
    {
        var acc = new Dictionary<(Guid, Guid, GraphEdgeKind), (double Conf, List<string> Evidence)>();
        void Add(Guid from, Guid to, GraphEdgeKind kind, double conf, string evidence)
        {
            if (from == to) return;
            var key = (from, to, kind);
            if (!acc.TryGetValue(key, out var v)) acc[key] = v = (conf, []);
            if (conf > v.Conf) acc[key] = v = (conf, v.Evidence);
            if (v.Evidence.Count < 6 && !v.Evidence.Contains(evidence)) v.Evidence.Add(evidence);
        }

        // ---- HTTP endpoints
        var provided = refs.Where(r => r.NodeKind == GraphNodeKind.Endpoint && r.Edge == GraphEdgeKind.Exposes)
            .Select(r => (r.Repo, Ep: ParseEndpoint(r.Key))).Where(x => x.Ep != null).Select(x => (x.Repo, Ep: x.Ep!.Value)).Distinct().ToList();
        var consumed = refs.Where(r => r.NodeKind == GraphNodeKind.Endpoint && r.Edge == GraphEdgeKind.Consumes)
            .Select(r => (r.Repo, Ep: ParseEndpoint(r.Key))).Where(x => x.Ep != null).Select(x => (x.Repo, Ep: x.Ep!.Value)).Distinct().ToList();
        // Relative calls from a repository that serves HTTP itself most likely go to its own backend (same origin),
        // so only pure clients (mobile apps, SPAs without a server) get the "base URL carries /api" matching.
        var servers = provided.Select(p => p.Repo).ToHashSet();
        foreach (var c in consumed)
        foreach (var p in provided)
        {
            if (c.Repo == p.Repo) continue;
            var conf = MatchEndpoint(c.Ep.Method, c.Ep.Segments, p.Ep.Method, p.Ep.Segments, allowBasePrefix: !servers.Contains(c.Repo));
            if (conf <= 0) continue;
            Add(c.Repo, p.Repo, GraphEdgeKind.Calls, conf, $"{c.Ep.Method} {c.Ep.Route} → {p.Ep.Method} {p.Ep.Route}");
        }

        // ---- packages
        var providers = new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);
        foreach (var repo in repos)
            foreach (var pkg in repo.Profile.ProvidesPackages)
            {
                var key = NormalizePackage(pkg);
                if (!providers.TryGetValue(key, out var l)) providers[key] = l = [];
                if (!l.Contains(repo.Id)) l.Add(repo.Id);
            }
        foreach (var r in refs.Where(r => r.NodeKind == GraphNodeKind.Package && r.Edge == GraphEdgeKind.DependsOn))
        {
            var key = NormalizePackage(r.Key.StartsWith("package:", StringComparison.Ordinal) ? r.Key[8..] : r.Key);
            if (!providers.TryGetValue(key, out var owners)) continue;
            foreach (var owner in owners) Add(r.Repo, owner, GraphEdgeKind.DependsOn, 0.9, $"package {key}");
        }

        // ---- topics
        var publishers = refs.Where(r => r.NodeKind == GraphNodeKind.Topic && r.Edge == GraphEdgeKind.Publishes).ToList();
        var subscribers = refs.Where(r => r.NodeKind == GraphNodeKind.Topic && r.Edge == GraphEdgeKind.Subscribes).ToList();
        foreach (var pub in publishers)
        foreach (var sub in subscribers)
        {
            if (pub.Repo == sub.Repo) continue;
            double conf = pub.Key == sub.Key ? 0.9 : LooseTopic(pub.Name) == LooseTopic(sub.Name) && LooseTopic(pub.Name).Length >= 4 ? 0.7 : 0;
            if (conf > 0) Add(pub.Repo, sub.Repo, GraphEdgeKind.Publishes, conf, $"topic {pub.Name}{(pub.Key == sub.Key ? "" : " ≈ " + sub.Name)}");
        }

        // ---- service names → repositories
        var byName = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var repo in repos)
        {
            byName.TryAdd(LooseName(repo.Name), repo.Id);
            var last = repo.Name.Split('/', '\\').Last();
            byName.TryAdd(LooseName(last), repo.Id);
        }
        foreach (var r in refs.Where(r => r.NodeKind == GraphNodeKind.Service))
        {
            var name = r.Key.StartsWith("service:", StringComparison.Ordinal) ? r.Key[8..] : r.Name;
            if (byName.TryGetValue(LooseName(name), out var target) && target != r.Repo)
                Add(r.Repo, target, r.Edge == GraphEdgeKind.DeploysWith ? GraphEdgeKind.DeploysWith : GraphEdgeKind.Calls, 0.75, $"service {name}");
        }

        return acc.Select(kv => new ResolvedLink(kv.Key.Item1, kv.Key.Item2, kv.Key.Item3, kv.Value.Conf, EvidencePrefix + string.Join("; ", kv.Value.Evidence))).ToList();
    }

    public readonly record struct Endpoint(string Method, string Route, string[] Segments);

    public static Endpoint? ParseEndpoint(string key)
    {
        if (!key.StartsWith("endpoint:", StringComparison.Ordinal)) return null;
        var rest = key[9..];
        var sp = rest.IndexOf(' ');
        if (sp <= 0) return null;
        var route = rest[(sp + 1)..];
        return new Endpoint(rest[..sp], route, route.Split('/', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Confidence that a consumer call reaches a provider endpoint (0 = no match). Methods must agree unless one side is ANY.
    /// Exact routes: 0.95 (0.85 via ANY). Consumer has extra leading segments (gateway/base path) and the provider route
    /// matches its tail on ≥ 2 segments: 0.7. Template segments <c>{}</c> match anything but count less.
    /// </summary>
    public static double MatchEndpoint(string consumerMethod, string[] consumer, string providerMethod, string[] provider, bool allowBasePrefix = true)
    {
        var methodsEqual = consumerMethod == providerMethod;
        var anyMethod = consumerMethod == "ANY" || providerMethod == "ANY";
        if (!methodsEqual && !anyMethod) return 0;
        if (provider.Length == 0 || consumer.Length == 0) return 0;
        if (consumer.Length == provider.Length)
        {
            if (!SegmentsMatch(consumer, 0, provider, out var wildcards)) return 0;
            if (wildcards == consumer.Length) return 0; // "/{}" vs "/{}" says nothing
            if (!WildcardsPlausible(consumer, provider)) return 0;
            var conf = methodsEqual ? 0.95 : 0.85;
            return wildcards > 0 && consumer.Zip(provider).Any(z => z.First != z.Second) ? conf - 0.1 : conf;
        }
        if (consumer.Length > provider.Length && provider.Length >= 2)
        {
            var offset = consumer.Length - provider.Length;
            if (!SegmentsMatch(consumer, offset, provider, out var wildcards)) return 0;
            if (provider.Length - wildcards < 2) return 0; // need at least two literal segments in common
            return methodsEqual ? 0.7 : 0.6;
        }
        if (allowBasePrefix && provider.Length > consumer.Length && provider.Length - consumer.Length <= 2)
        {
            // The client's base URL carries the API prefix: `${API_BASE}Cart` with API_BASE = "https://host/api/"
            // calls the provider's "/api/cart". Only conventional prefixes qualify, never an arbitrary leading segment,
            // and placeholders must line up exactly (a client's "{id}" never stands for the provider's literal "phone").
            var offset = provider.Length - consumer.Length;
            if (!provider.Take(offset).All(IsBasePathSegment)) return 0;
            for (var i = 0; i < consumer.Length; i++)
                if (consumer[i] != provider[offset + i]) return 0;
            var literals = consumer.Count(s => s != "{}");
            if (literals < 1) return 0;
            var conf = methodsEqual ? 0.7 : 0.6;
            return literals >= 2 ? conf : conf - 0.1;
        }
        return 0;
    }

    /// <summary>
    /// Placeholders standing in for literals must be believable: never crossed (the consumer's literal against a provider
    /// placeholder <i>and</i> a consumer placeholder against a provider literal, as in <c>customers/dashboard/{}</c> vs
    /// <c>customers/{}/history</c>), and whenever a literal is matched by a placeholder at least two literals must agree
    /// exactly (<c>order/refund</c> vs <c>{}/refund</c> is too thin).
    /// </summary>
    private static bool WildcardsPlausible(string[] consumer, string[] provider)
    {
        int consumerLiteralVsWildcard = 0, consumerWildcardVsLiteral = 0, equalLiterals = 0;
        for (var i = 0; i < consumer.Length; i++)
        {
            var (a, b) = (consumer[i], provider[i]);
            if (a == b) { if (a != "{}") equalLiterals++; }
            else if (b == "{}") consumerLiteralVsWildcard++;
            else if (a == "{}") consumerWildcardVsLiteral++;
        }
        if (consumerLiteralVsWildcard > 0 && consumerWildcardVsLiteral > 0) return false;
        if (consumerLiteralVsWildcard + consumerWildcardVsLiteral > 0 && equalLiterals < 2) return false;
        return true;
    }

    private static bool IsBasePathSegment(string segment) => BasePathSegmentRegex().IsMatch(segment);

    [GeneratedRegex(@"^(?:api|apis|rest|services?|v\d+(?:\.\d+)?)$")]
    private static partial Regex BasePathSegmentRegex();

    private static bool SegmentsMatch(string[] consumer, int offset, string[] provider, out int wildcards)
    {
        wildcards = 0;
        for (var i = 0; i < provider.Length; i++)
        {
            var a = consumer[offset + i];
            var b = provider[i];
            if (a == b) { if (a == "{}") wildcards++; continue; }
            if (a == "{}" || b == "{}") { wildcards++; continue; }
            return false;
        }
        return true;
    }

    private static string NormalizePackage(string pkg) => pkg.Trim().ToLowerInvariant();

    /// <summary><c>OrderCreatedEvent</c>, <c>order-created</c>, <c>orders.order_created.v1</c> → <c>ordercreated</c>.</summary>
    public static string LooseTopic(string name)
    {
        var n = name.ToLowerInvariant();
        n = Regex.Replace(n, @"[.\-_/:]v\d+$", "");
        var parts = Regex.Split(n, @"[.:/]").Where(p => p.Length > 0).ToArray();
        n = parts.Length > 0 ? parts[^1] : n;
        n = Regex.Replace(n, "[^a-z0-9]", "");
        foreach (var suffix in new[] { "integrationevent", "event", "message", "msg", "command", "notification" })
            if (n.EndsWith(suffix, StringComparison.Ordinal) && n.Length > suffix.Length + 3) { n = n[..^suffix.Length]; break; }
        return n;
    }

    private static string LooseName(string name) => Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]", "");

    private async Task ReplaceAsync(Guid workspaceId, List<Repository> repos, List<ResolvedLink> links, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var del = new NpgsqlCommand("DELETE FROM graph_edges WHERE workspace_id = @ws AND evidence LIKE 'resolver:%'", conn, tx))
        {
            del.Parameters.Add(new NpgsqlParameter<Guid>("ws", workspaceId));
            await del.ExecuteNonQueryAsync(ct);
        }
        if (links.Count > 0)
        {
            var ids = await GraphWriter.UpsertNodesAsync(conn, tx, workspaceId, repos.Select(GraphWriter.RepoNode), ct);
            foreach (var group in links.GroupBy(l => l.SourceRepo))
            {
                var edges = group.Select(l => new GraphWriter.EdgeSpec(GraphKeys.Repository(l.SourceRepo), GraphKeys.Repository(l.TargetRepo), l.Kind,
                    Math.Min(l.Confidence, 0.95), null, null, l.Evidence.Length > 500 ? l.Evidence[..500] : l.Evidence));
                await GraphWriter.InsertEdgesAsync(conn, tx, workspaceId, group.Key, edges, ids, ct);
            }
        }
        await tx.CommitAsync(ct);
    }
}
