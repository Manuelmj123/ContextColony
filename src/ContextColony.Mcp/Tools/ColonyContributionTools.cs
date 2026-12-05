using System.ComponentModel;
using System.Text;
using ContextColony.Application.Contracts;
using ContextColony.Application.Knowledge;
using ContextColony.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using static ContextColony.Mcp.Tools.ToolHelpers;

#pragma warning disable IDE1006

namespace ContextColony.Mcp.Tools;

/// <summary>One durable learning inside <c>submit_task_learning</c>.</summary>
public sealed class LearningItem
{
    [Description("Knowledge type: BusinessRule, Workflow, Decision, Convention, KnownIssue, Solution, ApiContract, Architecture, Integration, Security, Glossary, DataModel, Deployment, Dependency, Overview or Other.")]
    public string Type { get; set; } = "Solution";

    [Description("Short, specific title (max 300 chars), e.g. 'Orders are soft-deleted via status=Cancelled'.")]
    public string Title { get; set; } = "";

    [Description("The knowledge in markdown: facts, rationale, how-to. Be concrete and verifiable; no secrets.")]
    public string Content { get; set; } = "";

    [Description("Optional tags.")]
    public string[]? Tags { get; set; }

    [Description("Optional repository name the learning belongs to (omit for cross-repository knowledge).")]
    public string? Repository { get; set; }

    [Description("Evidence references: 'path', 'path:42', 'path:10-30', optionally prefixed 'repo@' (e.g. 'orders-api@src/Orders/OrderService.cs:40-72'), or a PR/issue URL. Evidence that matches indexed files raises trust and may allow auto-acceptance.")]
    public string[]? Evidence { get; set; }

    [Description("Your confidence 0..1 (default 0.7).")]
    public double? Confidence { get; set; }
}

/// <summary>
/// Tools that write to the collective memory. Contributions are never trusted blindly: the learning service
/// validates evidence against the index, sanitizes text, deduplicates, and applies the workspace review policy
/// (manual review or auto-accept with verified evidence). Everything is attributed to the agent and audited.
/// </summary>
[McpServerToolType]
public sealed class ColonyContributionTools(McpToolRunner runner, IServiceProvider services)
{
    private ILearningService Learning => services.GetRequiredService<ILearningService>();

    [McpServerTool(Name = "propose_knowledge_update", Title = "Propose knowledge", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Contribute ONE piece of durable engineering knowledge (business rule, convention, decision, known issue, solution…),
        or propose a correction to an existing entry by passing updates_entry_id. Requires the Contribute scope.
        Contributions are validated and REVIEWED: depending on workspace policy they become active immediately (when evidence
        references real indexed files) or wait for human review. Include evidence (file:line) whenever possible.
        Don't submit trivia, secrets, or facts that are obvious from a single file.
        """)]
    public Task<string> ProposeKnowledgeUpdate(
        [Description("Knowledge type: BusinessRule, Workflow, Decision, Convention, KnownIssue, Solution, ApiContract, Architecture, Integration, Security, Glossary, DataModel, Deployment, Dependency, Overview, Other.")] string type,
        [Description("Short, specific title (max 300 chars).")] string title,
        [Description("Markdown content: the fact/rule/solution and why it matters.")] string content,
        [Description("Optional tags.")] string[]? tags = null,
        [Description("Optional repository name this knowledge belongs to (omit for cross-repository knowledge).")] string? repository = null,
        [Description("Evidence references: 'path', 'path:42', 'path:10-30', optional 'repo@' prefix, or a URL.")] string[]? evidence = null,
        [Description("Your confidence 0..1 (default 0.7).")] double? confidence = null,
        [Description("Id of an existing knowledge entry this corrects/extends (creates a new revision proposal).")] string? updates_entry_id = null,
        CancellationToken cancellationToken = default)
        => runner.RunAsync("propose_knowledge_update", new { type, title, tags, repository, evidence, confidence, updates_entry_id, contentLength = content?.Length },
            McpToolRunner.Requirement.Contribute, async (actor, ct) =>
        {
            var request = BuildProposal(type, title, content, tags, repository, evidence, confidence, updates_entry_id);
            var result = await Learning.ProposeAsync(actor, request, ct);
            return new ToolOutput(FormatResult(result), 1, [result.Id]);
        }, cancellationToken);

    [McpServerTool(Name = "submit_task_learning", Title = "Submit task learning (call at the end)", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        CALL AT THE END of a task. Records what was done (summary, repositories and files touched), which retrieved knowledge
        helped or misled you (by id), and any durable learnings worth sharing with future sessions and other engineers' agents.
        Requires the Contribute scope. Learnings go through the same validation and review as propose_knowledge_update.
        Keep it factual; one learning per distinct insight.
        """)]
    public Task<string> SubmitTaskLearning(
        [Description("The task you worked on (one sentence).")] string task,
        [Description("What was done and the outcome, in a few sentences.")] string summary,
        [Description("Durable learnings to contribute (may be empty).")] LearningItem[]? learnings = null,
        [Description("Repository names you changed or inspected.")] string[]? repositories_touched = null,
        [Description("Files you changed (repo-relative paths).")] string[]? files_changed = null,
        [Description("Knowledge ids that were helpful.")] string[]? helpful_knowledge_ids = null,
        [Description("Knowledge ids that were wrong, outdated or unhelpful.")] string[]? unhelpful_knowledge_ids = null,
        CancellationToken cancellationToken = default)
        => runner.RunAsync("submit_task_learning",
            new { task, summaryLength = summary?.Length, learnings = learnings?.Select(l => new { l.Type, l.Title, l.Repository }), repositories_touched, files_changed, helpful_knowledge_ids, unhelpful_knowledge_ids },
            McpToolRunner.Requirement.Contribute, async (actor, ct) =>
        {
            var items = (learnings ?? []).Take(20)
                .Select(l => BuildProposal(l.Type, l.Title, l.Content, l.Tags, l.Repository, l.Evidence, l.Confidence, null)).ToList();
            var request = new TaskLearningRequest(
                Required(task, nameof(task), 2000), Required(summary, nameof(summary), 20000), items,
                repositories_touched?.Take(50).ToList(), files_changed?.Take(200).ToList(),
                helpful_knowledge_ids?.Take(100).Select(i => ParseId(i, "helpful_knowledge_ids")).ToList(),
                unhelpful_knowledge_ids?.Take(100).Select(i => ParseId(i, "unhelpful_knowledge_ids")).ToList());
            var result = await Learning.SubmitTaskLearningAsync(actor, request, ct);
            var sb = new StringBuilder();
            sb.AppendLine("## Task learning recorded");
            sb.AppendLine(result.Message);
            sb.AppendLine($"- feedback recorded: {result.FeedbackRecorded}");
            foreach (var r in result.Results) sb.Append(FormatResult(r));
            return new ToolOutput(sb.ToString(), result.Results.Count, result.Results.Select(r => r.Id).ToList());
        }, cancellationToken);

    [McpServerTool(Name = "submit_knowledge_feedback", Title = "Rate knowledge", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Tell the colony whether a knowledge entry (id from any tool result) was helpful for your task. This trains ranking:
        helpful entries rise, misleading ones sink and get flagged for review. Allowed with the Read scope. Cheap — use it often.
        If an entry is factually WRONG, also call report_knowledge_conflict.
        """)]
    public Task<string> SubmitKnowledgeFeedback(
        [Description("Knowledge entry id (GUID) from a tool result.")] string knowledge_id,
        [Description("true if it helped, false if it was irrelevant, outdated or misleading.")] bool helpful,
        [Description("Optional short comment explaining why.")] string? comment = null,
        [Description("Optional task you were working on.")] string? task = null,
        CancellationToken cancellationToken = default)
        => runner.RunAsync("submit_knowledge_feedback", new { knowledge_id, helpful, comment, task }, McpToolRunner.Requirement.Read, async (actor, ct) =>
        {
            var id = ParseId(knowledge_id, nameof(knowledge_id));
            await Learning.RecordFeedbackAsync(actor, new FeedbackRequest(id, null, helpful, Optional(comment, nameof(comment), 2000), Optional(task, nameof(task), 2000)), ct);
            return new ToolOutput($"Feedback recorded for `{id}` ({(helpful ? "helpful" : "not helpful")}). Thank you.", 1, [id]);
        }, cancellationToken);

    [McpServerTool(Name = "report_knowledge_conflict", Title = "Report knowledge conflict", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Report that a knowledge entry is wrong, outdated, a duplicate, or contradicts another entry or the actual code.
        Opens a conflict for human review and lowers the entry's trust until resolved. Requires the Contribute scope.
        Describe concretely what is wrong and cite the code that proves it (file:line).
        """)]
    public Task<string> ReportKnowledgeConflict(
        [Description("Id of the problematic knowledge entry.")] string knowledge_id,
        [Description("Conflict kind: Contradiction, Duplicate, Outdated or Incorrect.")] string kind,
        [Description("What is wrong and the evidence (e.g. 'Code at orders-api@src/OrderService.cs:88 now allows cancellation after shipping').")] string description,
        [Description("Optional id of the other entry it contradicts/duplicates.")] string? other_knowledge_id = null,
        CancellationToken cancellationToken = default)
        => runner.RunAsync("report_knowledge_conflict", new { knowledge_id, kind, description, other_knowledge_id }, McpToolRunner.Requirement.Contribute, async (actor, ct) =>
        {
            var id = ParseId(knowledge_id, nameof(knowledge_id));
            Guid? other = string.IsNullOrWhiteSpace(other_knowledge_id) ? null : ParseId(other_knowledge_id, nameof(other_knowledge_id));
            var conflict = await Learning.ReportConflictAsync(actor,
                new ConflictReportRequest(id, ParseEnum<ConflictKind>(kind, "conflict kind"), Required(description, nameof(description), 4000), other), ct);
            return new ToolOutput($"Conflict `{conflict.Id}` opened ({conflict.Kind}, status {conflict.Status}) on `{conflict.KnowledgeEntryId}`. A maintainer will review it.", 1,
                other is null ? [id] : [id, other.Value]);
        }, cancellationToken);

    private static ProposeKnowledgeRequest BuildProposal(string? type, string? title, string? content, string[]? tags, string? repository, string[]? evidence, double? confidence, string? updatesEntryId)
    {
        var repo = Optional(repository, nameof(repository), 200);
        if (confidence is < 0 or > 1) throw new McpToolInputException("'confidence' must be between 0 and 1.");
        return new ProposeKnowledgeRequest(
            ParseEnum<KnowledgeType>(type, "knowledge type"),
            Required(title, nameof(title), 300),
            Required(content, nameof(content), 20000),
            tags?.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Where(t => t.Length <= 50).Distinct().Take(20).ToList(),
            repo,
            ParseEvidence(evidence, repo),
            confidence,
            string.IsNullOrWhiteSpace(updatesEntryId) ? null : ParseId(updatesEntryId, "updates_entry_id"));
    }

    private static string FormatResult(ProposeKnowledgeResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"- `{r.Id}` → **{r.Status}**: {r.Message}");
        if (r.DuplicateOfId is not null) sb.AppendLine($"  duplicate of `{r.DuplicateOfId}` (consider submit_knowledge_feedback or propose an update to it instead)");
        foreach (var w in r.ValidationWarnings ?? []) sb.AppendLine($"  warning: {w}");
        return sb.ToString();
    }
}
