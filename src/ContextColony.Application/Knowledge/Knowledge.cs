using ContextColony.Application.Abstractions;
using ContextColony.Application.Contracts;
using ContextColony.Domain.Enums;

namespace ContextColony.Application.Knowledge;

/// <summary>Hybrid retrieval: vector + full-text + exact identifier + graph proximity + learned rank boosts.</summary>
public interface IRetrievalService
{
    Task<IReadOnlyList<CodeHitDto>> SearchCodeAsync(SearchScope scope, CodeSearchRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<KnowledgeHitDto>> SearchKnowledgeAsync(SearchScope scope, KnowledgeSearchRequest request, CancellationToken ct = default);
}

/// <summary>Assembles token-budgeted, cross-repository context for an engineering task.</summary>
public interface ITaskContextService
{
    Task<TaskContextDto> GetTaskContextAsync(ActorContext actor, TaskContextRequest request, CancellationToken ct = default);
}

public interface IImpactAnalysisService
{
    Task<ImpactDto> AnalyzeAsync(ActorContext actor, ImpactRequest request, CancellationToken ct = default);
}

/// <summary>Read models for overview / repository / API / dependency / graph questions.</summary>
public interface IKnowledgeQueryService
{
    Task<SystemOverviewDto> GetSystemOverviewAsync(ActorContext actor, CancellationToken ct = default);
    /// <summary>Repository may be a name or id. Returns null if not found / not accessible.</summary>
    Task<RepositoryContextDto?> GetRepositoryContextAsync(ActorContext actor, string repository, CancellationToken ct = default);
    Task<IReadOnlyList<RelationshipDto>> GetRelationshipsAsync(ActorContext actor, string? repository, CancellationToken ct = default);
    Task<ApiContractDto> GetApiContractAsync(ActorContext actor, string query, string? repository, CancellationToken ct = default);
    Task<DependenciesDto?> GetDependenciesAsync(ActorContext actor, string repository, CancellationToken ct = default);
    /// <summary>Knowledge of given types (decisions, conventions, known issues, workflows, solutions), optionally filtered by query/repository.</summary>
    Task<IReadOnlyList<KnowledgeHitDto>> GetKnowledgeByTypeAsync(ActorContext actor, IReadOnlyList<KnowledgeType> types, string? query, string? repository, int limit, CancellationToken ct = default);
    Task<GraphDto> GetGraphAsync(ActorContext actor, GraphQuery query, CancellationToken ct = default);
    Task<KnowledgeDetailDto?> GetKnowledgeDetailAsync(ActorContext actor, Guid id, CancellationToken ct = default);
    Task<PagedResult<KnowledgeSummaryDto>> ListKnowledgeAsync(ActorContext actor, string? query, IReadOnlyList<KnowledgeType>? types, IReadOnlyList<KnowledgeStatus>? statuses, Guid? repositoryId, int page, int pageSize, CancellationToken ct = default);
}

/// <summary>
/// The learning lifecycle: Discover → Extract → Validate → Store → Retrieve → Feedback → Consolidate → Reevaluate.
/// Agent contributions are validated (evidence checked against the index, sanitized, deduplicated) and
/// accepted only per the workspace <see cref="ReviewPolicy"/>.
/// </summary>
public interface ILearningService
{
    Task<ProposeKnowledgeResult> ProposeAsync(ActorContext actor, ProposeKnowledgeRequest request, CancellationToken ct = default);
    Task<TaskLearningResult> SubmitTaskLearningAsync(ActorContext actor, TaskLearningRequest request, CancellationToken ct = default);
    Task RecordFeedbackAsync(ActorContext actor, FeedbackRequest request, CancellationToken ct = default);
    Task<ConflictDto> ReportConflictAsync(ActorContext actor, ConflictReportRequest request, CancellationToken ct = default);
    Task<KnowledgeSummaryDto> ReviewAsync(ActorContext actor, Guid entryId, ReviewRequest request, CancellationToken ct = default);
    Task<KnowledgeSummaryDto> EditAsync(ActorContext actor, Guid entryId, EditKnowledgeRequest request, CancellationToken ct = default);
    Task<ConflictDto> ResolveConflictAsync(ActorContext actor, Guid conflictId, ResolveConflictRequest request, CancellationToken ct = default);
    /// <summary>Records which knowledge was returned to whom (retrieval counts; gaps when nothing good was found).</summary>
    Task RecordRetrievalAsync(Guid workspaceId, string query, IReadOnlyList<Guid> knowledgeIds, double bestScore, CancellationToken ct = default);
    Task<LearningStatsDto> GetStatsAsync(ActorContext actor, int days, CancellationToken ct = default);
    Task<IReadOnlyList<LearningTimelineItemDto>> GetTimelineAsync(ActorContext actor, int limit, CancellationToken ct = default);
    Task<IReadOnlyList<ConflictDto>> ListConflictsAsync(ActorContext actor, ConflictStatus? status, CancellationToken ct = default);
    Task<IReadOnlyList<GapDto>> ListGapsAsync(ActorContext actor, CancellationToken ct = default);
}

/// <summary>Deterministic (and optionally AI-assisted) knowledge generation from indexed code.</summary>
public interface IKnowledgeExtractionService
{
    /// <summary>Create/update Extracted knowledge for a repository (overview, API catalog, data model, dependencies, integrations) — idempotent via SourceKey.</summary>
    Task<int> ExtractForRepositoryAsync(Guid repositoryId, CancellationToken ct = default);
    /// <summary>Learn from new commits (merge/PR commits → Proposed/Active change knowledge).</summary>
    Task<int> LearnFromCommitsAsync(Guid repositoryId, IReadOnlyList<Indexing.CommitInfo> commits, CancellationToken ct = default);
}

public interface IConsolidationService
{
    /// <summary>Dedupe/merge, detect contradictions, mark outdated, recompute rank boosts, detect gaps, apply retention.</summary>
    Task<ConsolidationResultDto> ConsolidateAsync(Guid workspaceId, CancellationToken ct = default);
    /// <summary>Re-verify knowledge whose evidence files changed (hash mismatch / deleted).</summary>
    Task<int> ReevaluateAsync(Guid workspaceId, Guid? repositoryId, CancellationToken ct = default);
}

/// <summary>Neutralizes prompt-injection in content that originated from indexed repositories or agents.</summary>
public interface IContentSanitizer
{
    /// <summary>Returns content safe to show an agent: strips/flags instruction-like patterns, hidden unicode, etc.</summary>
    string SanitizeForAgent(string content, out bool flagged);
    /// <summary>Validates contributed text; returns warnings (and flagged=true if it looks like an injection attempt).</summary>
    IReadOnlyList<string> ValidateContribution(string title, string content, out bool rejected);
}
