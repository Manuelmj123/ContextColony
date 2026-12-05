using System.Text;
using ContextColony.Application.Abstractions;
using ContextColony.Application.Contracts;
using ContextColony.Application.Indexing;
using ContextColony.Application.Knowledge;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ContextColony.Infrastructure.Knowledge;

/// <summary>
/// get_task_context — the flagship tool. Given a task description (plus optional repo/file hints) it assembles
/// exactly what an engineer would want before starting: which repositories are affected (including other
/// repositories that consume what the task touches), the conventions to follow, relevant decisions, known
/// issues, prior solutions to similar tasks, the relevant code, and warnings — packed into a token budget.
/// <para>
/// Pipeline: analyze text → hybrid retrieval (knowledge + code) → score repositories (hits, hints, graph
/// neighbours) → partition knowledge by type and top up conventions → warnings → priority + diversity packing
/// (<see cref="TokenPacker"/>) → markdown. (Retrieval signals / gap detection are recorded by the calling MCP/REST layer via
/// <see cref="ILearningService.RecordRetrievalAsync"/>.)
/// </para>
/// </summary>
public sealed class TaskContextService(
    ColonyDbContext db, RetrievalService retrieval, KnowledgeQueryService queries) : ITaskContextService
{
    public const double WeakResultThreshold = 0.35;

    public async Task<TaskContextDto> GetTaskContextAsync(ActorContext actor, TaskContextRequest request, CancellationToken ct = default)
    {
        if (!actor.CanRead) throw new UnauthorizedAccessException("Read access is required.");
        var task = (request.Task ?? "").Trim();
        if (task.Length == 0) throw new ArgumentException("Task description is required.", nameof(request));
        if (task.Length > 8000) task = task[..8000];

        var ws = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == actor.WorkspaceId, ct) ?? throw new KeyNotFoundException("Workspace not found.");
        var budget = Math.Clamp(request.MaxTokens ?? ws.Settings.DefaultContextTokenBudget, 400, 64000);
        var repos = await queries.AccessibleReposAsync(actor, ct);
        var names = repos.ToDictionary(r => r.Id, r => r.Name);
        var fileHints = (request.FileHints ?? []).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim().Replace('\\', '/').TrimStart('.', '/')).Take(20).ToList();
        var hinted = (request.RepositoryHints ?? []).Select(h => KnowledgeQueryService.Resolve(repos, h)).Where(r => r is not null).Select(r => r!.Id).Distinct().ToList();

        var query = fileHints.Count == 0 ? task : task + "\n" + string.Join(' ', fileHints.Select(Path.GetFileNameWithoutExtension));
        var scope = new SearchScope(actor.WorkspaceId, actor.AllowedRepositoryIds);
        var knowledge = (await retrieval.SearchKnowledgeAsync(scope, new KnowledgeSearchRequest(query, 40), ct)).ToList();
        var code = (await retrieval.SearchCodeAsync(scope, new CodeSearchRequest(query, 30), ct)).ToList();

        // ---- file hints: direct lookups
        var repoScores = new Dictionary<Guid, (double Score, List<string> Reasons)>();
        void Score(Guid repo, double s, string reason)
        {
            if (!names.ContainsKey(repo)) return;
            var cur = repoScores.GetValueOrDefault(repo, (0, []));
            if (!cur.Item2.Contains(reason) && cur.Item2.Count < 4) cur.Item2.Add(reason);
            repoScores[repo] = (cur.Item1 + s, cur.Item2);
        }
        if (fileHints.Count > 0)
        {
            var allowed = repos.Select(r => r.Id).ToList();
            var hintedFiles = new List<SourceFile>();
            foreach (var hint in fileHints)
            {
                var h = hint;
                hintedFiles.AddRange(await db.SourceFiles.AsNoTracking()
                    .Where(f => f.WorkspaceId == actor.WorkspaceId && allowed.Contains(f.RepositoryId) && (f.Path == h || f.Path.EndsWith("/" + h)))
                    .Take(5).ToListAsync(ct));
            }
            foreach (var f in hintedFiles) Score(f.RepositoryId, 1.5, "file hint");
            var fileIds = hintedFiles.Select(f => f.Id).ToList();
            var syms = await db.CodeSymbols.AsNoTracking().Where(s => fileIds.Contains(s.FileId))
                .OrderBy(s => s.Kind == SymbolKind.Endpoint ? 0 : s.Kind == SymbolKind.Class || s.Kind == SymbolKind.Interface ? 1 : 2).ThenBy(s => s.StartLine)
                .Take(12).ToListAsync(ct);
            var qa = QueryAnalysis.Analyze(query);
            foreach (var s in syms.Where(s => code.All(c => c.SymbolId != s.Id)))
                code.Add(retrieval.ToHit(s, names, 0.6, ["file-hint"], qa));
        }
        foreach (var r in hinted) Score(r, 2.0, "hinted");
        foreach (var c in code.Take(30)) Score(c.RepositoryId, c.Score, "code matches");
        foreach (var k in knowledge.Where(k => k.Knowledge.RepositoryId is not null)) Score(k.Knowledge.RepositoryId!.Value, k.Score * 0.8, "knowledge matches");

        // ---- graph neighbours: repositories consuming/producing what the matched code touches
        var graph = await GraphSnapshot.LoadAsync(db, actor.WorkspaceId, ct);
        var graphReasons = new Dictionary<Guid, string>();
        foreach (var hit in code.Where(c => c.Score >= 0.25).Take(15))
        {
            foreach (var node in ResourceNodesFor(graph, hit))
            {
                foreach (var e in graph.Incoming[node.Id])
                {
                    if (graph.ActorRepo(e) is not { } other || other == hit.RepositoryId || !actor.CanAccessRepository(other)) continue;
                    var label = $"{e.Kind.ToString().ToLowerInvariant()} {GraphSnapshot.DisplayName(node)}";
                    Score(other, 0.5 * hit.Score, label);
                    graphReasons.TryAdd(other, label);
                }
            }
        }

        var maxRepo = repoScores.Count == 0 ? 0 : repoScores.Values.Max(v => v.Score);
        var affected = repoScores.Where(kv => kv.Value.Score >= Math.Max(0.15, maxRepo * 0.25))
            .OrderByDescending(kv => kv.Value.Score).Take(6)
            .Select(kv => new AffectedRepositoryDto(kv.Key, names[kv.Key], Math.Round(Math.Min(1, kv.Value.Score / Math.Max(1e-9, maxRepo)), 3), string.Join(", ", kv.Value.Reasons)))
            .ToList();
        var affectedIds = affected.Select(a => a.Id).ToHashSet();

        // ---- knowledge partitions (+ conventions that apply even without lexical overlap)
        var conventions = knowledge.Where(k => k.Knowledge.Type == KnowledgeType.Convention).ToList();
        var browseConventions = await queries.GetKnowledgeByTypeAsync(actor, [KnowledgeType.Convention], null, null, 30, ct);
        foreach (var c in browseConventions.Where(c => (c.Knowledge.RepositoryId is null || affectedIds.Contains(c.Knowledge.RepositoryId.Value)) && conventions.All(x => x.Knowledge.Id != c.Knowledge.Id)).Take(6))
            conventions.Add(c with { Score = Math.Round(c.Score * 0.6, 4), MatchReasons = ["applies-to-repository"] });
        var decisions = knowledge.Where(k => k.Knowledge.Type == KnowledgeType.Decision).ToList();
        var issues = knowledge.Where(k => k.Knowledge.Type == KnowledgeType.KnownIssue).ToList();
        var solutions = knowledge.Where(k => k.Knowledge.Type == KnowledgeType.Solution).ToList();
        var general = knowledge.Where(k => k.Knowledge.Type is not (KnowledgeType.Convention or KnowledgeType.Decision or KnowledgeType.KnownIssue or KnowledgeType.Solution)).ToList();

        // Knowledge in affected repositories is more relevant than lookalikes elsewhere.
        KnowledgeHitDto Boost(KnowledgeHitDto h) => h.Knowledge.RepositoryId is { } r && affectedIds.Contains(r) ? h with { Score = Math.Min(1, h.Score * 1.1) } : h;

        // ---- relationships among affected repos
        var allRels = KnowledgeQueryService.FilterAccess(RelationshipBuilder.Build(graph), actor);
        var rels = allRels.Where(r => affectedIds.Contains(r.SourceRepositoryId) && affectedIds.Contains(r.TargetRepositoryId)).ToList();
        if (rels.Count == 0 && affected.Count > 0)
            rels = allRels.Where(r => r.SourceRepositoryId == affected[0].Id || r.TargetRepositoryId == affected[0].Id).Take(8).ToList();

        // ---- pack
        var items = new List<PackItem>();
        void AddKnowledge(IEnumerable<KnowledgeHitDto> hits, string section, double weight)
        {
            foreach (var h in hits.Select(Boost))
                items.Add(new PackItem("k:" + h.Knowledge.Id, section, h.Score * weight, ColonyMarkdown.Knowledge(h, 1400), ColonyMarkdown.Knowledge(h, 260), "k:" + (h.Knowledge.RepositoryId?.ToString() ?? "ws") + ":" + h.Knowledge.Type));
        }
        AddKnowledge(conventions, "Conventions", 1.05);
        AddKnowledge(issues, "Known issues", 1.0);
        AddKnowledge(decisions, "Decisions", 0.95);
        AddKnowledge(solutions, "Prior solutions", 0.95);
        AddKnowledge(general, "Knowledge", 0.9);
        foreach (var c in code)
        {
            var compact = string.Join('\n', c.Snippet.Split('\n').Take(8)) + (c.Snippet.Count(ch => ch == '\n') >= 8 ? "\n…" : "");
            items.Add(new PackItem("c:" + c.SymbolId, "Relevant code", c.Score * 0.85, ColonyMarkdown.Code(c), ColonyMarkdown.Code(c, compact), "c:" + c.RepositoryId + ":" + c.FilePath));
        }
        // dedupe (a knowledge hit can appear in two partitions)
        items = items.GroupBy(i => i.Id).Select(g => g.OrderByDescending(i => i.Priority).First()).ToList();

        var includedKnowledgeIds = new List<Guid>();
        var warnings = new List<string>();
        AddRepositoryWarnings(warnings, repos.Where(r => affectedIds.Contains(r.Id)));

        var header = new StringBuilder();
        header.Append("# Task context\nTask: ").Append(ColonyMarkdown.OneLine(task)).Append('\n').Append(ColonyMarkdown.UntrustedNote).Append('\n');
        if (affected.Count > 0)
        {
            header.Append("\n## Affected repositories\n");
            foreach (var a in affected) header.Append($"- **{a.Name}** ({a.Score:0.00}) — {a.Reason}\n");
        }
        if (rels.Count > 0)
        {
            header.Append("\n## Relationships\n");
            foreach (var r in rels.Take(12)) header.Append(ColonyMarkdown.Relationship(r)).Append('\n');
        }
        const string footer = "\nAfter the task: `submit_task_learning` (what you learned + helpful/unhelpful knowledge ids). Report wrong entries with `report_knowledge_conflict`.\n";
        var reserve = TokenPacker.Estimate(header.ToString()) + TokenPacker.Estimate(footer) + 220; // warnings reserve
        var packed = TokenPacker.Pack(items, Math.Max(150, budget - reserve));

        // ---- warnings that depend on what was included
        var packedK = packed.Where(p => p.Item.Id.StartsWith("k:", StringComparison.Ordinal)).Select(p => Guid.Parse(p.Item.Id[2..])).ToHashSet();
        var allHits = conventions.Concat(decisions).Concat(issues).Concat(solutions).Concat(general).GroupBy(h => h.Knowledge.Id).ToDictionary(g => g.Key, g => g.First());
        includedKnowledgeIds.AddRange(packedK);
        var included = packedK.Select(id => allHits[id].Knowledge).ToList();
        var disputed = included.Where(k => k.Verification == VerificationStatus.Disputed || k.Status == KnowledgeStatus.NeedsReview).ToList();
        if (disputed.Count > 0) warnings.Add($"{disputed.Count} included entr{(disputed.Count == 1 ? "y is" : "ies are")} disputed or flagged for review: {string.Join(", ", disputed.Take(4).Select(k => k.Id))}.");
        var lowTrust = included.Count(k => k.Verification != VerificationStatus.Verified && (k.Origin is KnowledgeOrigin.AiInferred or KnowledgeOrigin.AgentContributed || k.Confidence < 0.5));
        if (lowTrust > 0) warnings.Add($"{lowTrust} included entr{(lowTrust == 1 ? "y is" : "ies are")} unverified agent/AI knowledge — confirm against the code before relying on it.");
        if (packedK.Count > 0)
        {
            var ids = packedK.ToList();
            var open = await db.KnowledgeConflicts.AsNoTracking()
                .Where(c => c.WorkspaceId == actor.WorkspaceId && c.Status == ConflictStatus.Open && (ids.Contains(c.KnowledgeEntryId) || (c.OtherEntryId != null && ids.Contains(c.OtherEntryId.Value))))
                .Select(c => c.KnowledgeEntryId).Distinct().ToListAsync(ct);
            if (open.Count > 0) warnings.Add($"Open conflicts exist for: {string.Join(", ", open.Take(5))}.");
        }
        var bestKnowledge = knowledge.Count == 0 ? 0 : knowledge.Max(k => k.Score);
        if (bestKnowledge < WeakResultThreshold) warnings.Add("Little documented knowledge matched this task (knowledge gap recorded) — please submit what you learn afterwards.");
        if (code.Count == 0) warnings.Add("No matching code was found; try naming identifiers, files or routes.");
        var dropped = items.Count - packed.Count;
        if (dropped > 0) warnings.Add($"{dropped} lower-ranked item(s) omitted to fit the {budget}-token budget; use search_code / search_knowledge for more.");

        // ---- render
        var md = new StringBuilder(header.ToString());
        if (warnings.Count > 0)
        {
            md.Append("\n## Warnings\n");
            foreach (var w in warnings) md.Append("- ").Append(w).Append('\n');
        }
        foreach (var section in new[] { "Conventions", "Known issues", "Decisions", "Prior solutions", "Knowledge", "Relevant code" })
        {
            var inSection = packed.Where(p => p.Item.Section == section).OrderByDescending(p => p.Item.Priority).ToList();
            if (inSection.Count == 0) continue;
            md.Append("\n## ").Append(section).Append('\n');
            foreach (var p in inSection) md.Append(p.Text);
        }
        md.Append(footer);
        var markdown = md.ToString();

        var packedIds = packed.Select(p => p.Item.Id).ToHashSet();
        List<KnowledgeHitDto> Kept(IEnumerable<KnowledgeHitDto> hits) => hits.Where(h => packedIds.Contains("k:" + h.Knowledge.Id)).ToList();
        var keptCode = code.Where(c => packedIds.Contains("c:" + c.SymbolId)).ToList();

        return new TaskContextDto(task, affected, keptCode, Kept(general), Kept(conventions), Kept(solutions), Kept(decisions), Kept(issues), rels, warnings,
            TokenPacker.Estimate(markdown), markdown);
    }

    /// <summary>Graph nodes representing what a code hit exposes/touches (endpoint, table, topic…).</summary>
    internal static IEnumerable<GraphNode> ResourceNodesFor(GraphSnapshot graph, CodeHitDto hit)
    {
        var result = new Dictionary<Guid, GraphNode>();
        foreach (var n in graph.Nodes.Values.Where(n => n.SymbolId == hit.SymbolId)) result[n.Id] = n;
        if (hit.Kind == SymbolKind.Endpoint)
        {
            var parts = hit.Name.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].StartsWith('/'))
            {
                var key = GraphKeys.Endpoint(parts[0], parts[1]);
                foreach (var n in graph.Nodes.Values.Where(n => n.Key == key)) result[n.Id] = n;
            }
        }
        if (hit.Kind == SymbolKind.Table)
        {
            var key = GraphKeys.Table(hit.Name);
            foreach (var n in graph.Nodes.Values.Where(n => n.Key == key)) result[n.Id] = n;
        }
        foreach (var e in graph.Edges.Where(e => e.EvidenceFilePath == hit.FilePath && graph.ActorRepo(e) == hit.RepositoryId &&
                                                 e.Kind is GraphEdgeKind.Exposes or GraphEdgeKind.Publishes or GraphEdgeKind.Writes or GraphEdgeKind.Reads or GraphEdgeKind.Consumes or GraphEdgeKind.Subscribes))
        {
            if (e.EvidenceLine is { } line && (line < hit.StartLine - 2 || line > hit.EndLine + 2) && hit.Kind != SymbolKind.Module) continue;
            var n = graph.Nodes[e.TargetNodeId];
            if (!graph.IsRepositoryNode(n)) result[n.Id] = n;
        }
        return result.Values;
    }

    internal static void AddRepositoryWarnings(List<string> warnings, IEnumerable<Repository> repos)
    {
        foreach (var r in repos)
        {
            if (r.Status == RepositoryStatus.Error) warnings.Add($"{r.Name}: last indexing failed ({ColonyMarkdown.OneLine(r.LastError)}); results may be stale.");
            else if (r.Status != RepositoryStatus.Ready) warnings.Add($"{r.Name} is {r.Status.ToString().ToLowerInvariant()}; results may be incomplete.");
            else if (r.LastIndexedAt is { } t && DateTimeOffset.UtcNow - t > TimeSpan.FromDays(7)) warnings.Add($"{r.Name} was last indexed {(int)(DateTimeOffset.UtcNow - t).TotalDays} days ago; index may be stale.");
        }
    }
}
