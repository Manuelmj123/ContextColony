using System.ComponentModel;
using ContextColony.Application.Knowledge;
using ContextColony.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using static ContextColony.Mcp.Tools.ToolHelpers;

#pragma warning disable IDE1006

namespace ContextColony.Mcp.Tools;

/// <summary>Typed shortcuts into the knowledge base (each maps to one or more <see cref="KnowledgeType"/>s).</summary>
[McpServerToolType]
public sealed class ColonyKnowledgeTools(McpToolRunner runner, IServiceProvider services)
{
    private Task<string> ByType(string tool, string heading, KnowledgeType[] types, string? query, string? repository, int? limit, CancellationToken cancellationToken, bool requireQuery = false)
        => runner.RunAsync(tool, new { query, repository, limit }, McpToolRunner.Requirement.Read, async (actor, ct) =>
        {
            var q = requireQuery ? Required(query, nameof(query), 500) : Optional(query, nameof(query), 500);
            var hits = await services.GetRequiredService<IKnowledgeQueryService>()
                .GetKnowledgeByTypeAsync(actor, types, q, Optional(repository, nameof(repository), 200), Clamp(limit, 10, 1, 50), ct);
            return new ToolOutput(Cap(McpFormat.KnowledgeHits(heading, hits, services.GetService<IContentSanitizer>()), 8000), hits.Count,
                hits.Select(h => h.Knowledge.Id).ToList(), q, BestScore(hits));
        }, cancellationToken);

    [McpServerTool(Name = "get_business_workflow", Title = "Business workflows & rules", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Returns documented business workflows and business rules (e.g. order lifecycle, refund approval, invoicing),
        including which repositories implement each step. Use when a task touches domain behaviour so you respect existing rules.
        """)]
    public Task<string> GetBusinessWorkflow(
        [Description("Optional topic, e.g. 'checkout', 'refund', 'order cancellation'. Omit to list the most relevant entries.")] string? query = null,
        [Description("Optional repository name/id to focus on.")] string? repository = null,
        [Description("Max entries (1-50, default 10).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => ByType("get_business_workflow", "Business workflows & rules", [KnowledgeType.Workflow, KnowledgeType.BusinessRule], query, repository, limit, cancellationToken);

    [McpServerTool(Name = "get_architecture_decisions", Title = "Architecture decisions", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Returns architecture decisions (ADRs) and architecture descriptions: why things are built the way they are, constraints,
        rejected alternatives. Check before proposing structural changes so you don't contradict an accepted decision.
        """)]
    public Task<string> GetArchitectureDecisions(
        [Description("Optional topic, e.g. 'messaging', 'database per service', 'authentication'.")] string? query = null,
        [Description("Optional repository name/id.")] string? repository = null,
        [Description("Max entries (1-50, default 10).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => ByType("get_architecture_decisions", "Architecture decisions", [KnowledgeType.Decision, KnowledgeType.Architecture], query, repository, limit, cancellationToken);

    [McpServerTool(Name = "get_coding_standards", Title = "Coding standards", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Returns coding conventions and standards that apply (naming, error handling, logging, testing, API style, folder layout…),
        workspace-wide and per repository. Follow them in the code you write.
        """)]
    public Task<string> GetCodingStandards(
        [Description("Optional repository name/id (workspace-wide conventions are always included).")] string? repository = null,
        [Description("Optional topic, e.g. 'error handling', 'tests', 'logging'.")] string? query = null,
        [Description("Max entries (1-50, default 15).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => ByType("get_coding_standards", "Coding standards", [KnowledgeType.Convention], query, repository, limit ?? 15, cancellationToken);

    [McpServerTool(Name = "get_known_issues", Title = "Known issues", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Returns known issues, pitfalls, gotchas and workarounds recorded by engineers and agents (flaky behaviour, edge cases, incidents).
        Check when debugging or before touching fragile areas.
        """)]
    public Task<string> GetKnownIssues(
        [Description("Optional symptom/topic, e.g. 'timeout calling billing', 'duplicate invoices'.")] string? query = null,
        [Description("Optional repository name/id.")] string? repository = null,
        [Description("Max entries (1-50, default 10).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => ByType("get_known_issues", "Known issues", [KnowledgeType.KnownIssue], query, repository, limit, cancellationToken);

    [McpServerTool(Name = "get_related_solutions", Title = "Related prior solutions", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Finds previously completed, similar tasks and their solutions (what was changed, where, and lessons learned),
        so you can reuse approaches instead of rediscovering them.
        """)]
    public Task<string> GetRelatedSolutions(
        [Description("Describe the problem or task, e.g. 'add pagination to orders endpoint'.")] string query,
        [Description("Optional repository name/id.")] string? repository = null,
        [Description("Max entries (1-50, default 8).")] int? limit = null,
        CancellationToken cancellationToken = default)
        => ByType("get_related_solutions", "Related solutions", [KnowledgeType.Solution], query, repository, limit ?? 8, cancellationToken, requireQuery: true);
}
