using ContextColony.Domain.Enums;

namespace ContextColony.Application.Contracts;

// All DTOs are serialized as camelCase JSON with enums as strings.

public sealed record EvidenceDto(
    Guid? RepositoryId, string? RepositoryName, string? FilePath, string? CommitSha,
    int? StartLine, int? EndLine, string? Excerpt, string? Url, bool Verified, DateTimeOffset CapturedAt);

public sealed record KnowledgeSummaryDto(
    Guid Id, KnowledgeType Type, string Title, string Content, IReadOnlyList<string> Tags,
    KnowledgeStatus Status, KnowledgeOrigin Origin, VerificationStatus Verification, double Confidence,
    Guid? RepositoryId, string? RepositoryName, int Version, string CreatedBy, ActorType CreatedByType,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int RetrievalCount, int UsefulCount, int NotUsefulCount,
    double RankBoost, IReadOnlyList<EvidenceDto> Evidence);

public sealed record KnowledgeRevisionDto(int Version, string Title, string Content, KnowledgeStatus Status, VerificationStatus Verification, double Confidence, string ChangedBy, string? ChangeReason, DateTimeOffset CreatedAt);

public sealed record KnowledgeDetailDto(
    KnowledgeSummaryDto Entry,
    IReadOnlyList<KnowledgeRevisionDto> Revisions,
    IReadOnlyList<KnowledgeSummaryDto> Related,
    IReadOnlyList<ConflictDto> Conflicts,
    IReadOnlyList<FeedbackDto> Feedback);

public sealed record FeedbackDto(Guid Id, Guid? KnowledgeEntryId, bool Helpful, string? Comment, string Actor, ActorType ActorType, DateTimeOffset CreatedAt);

public sealed record ConflictDto(
    Guid Id, Guid KnowledgeEntryId, string? KnowledgeTitle, Guid? OtherEntryId, string? OtherTitle,
    ConflictKind Kind, ConflictStatus Status, string Description, string ReportedBy, string? Resolution,
    DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt);

public sealed record GapDto(Guid Id, string Query, int Occurrences, double BestScore, GapStatus Status, DateTimeOffset LastSeenAt);

// ---------- Search ----------

public sealed record SearchScope(Guid WorkspaceId, IReadOnlyList<Guid>? AllowedRepositoryIds = null, IReadOnlyList<Guid>? RepositoryIds = null);

public sealed record CodeSearchRequest(string Query, int Limit = 10, IReadOnlyList<SymbolKind>? Kinds = null, IReadOnlyList<string>? Languages = null);

public sealed record CodeHitDto(
    Guid SymbolId, Guid RepositoryId, string RepositoryName, string FilePath, SymbolKind Kind,
    string Name, string FullyQualifiedName, string? Signature, int StartLine, int EndLine,
    string Snippet, string? Summary, double Score, string CommitSha, IReadOnlyList<string> MatchReasons);

public sealed record KnowledgeSearchRequest(
    string Query, int Limit = 10, IReadOnlyList<KnowledgeType>? Types = null,
    bool IncludeUnverified = true, bool IncludeProposed = false, bool IncludeOutdated = false);

public sealed record KnowledgeHitDto(KnowledgeSummaryDto Knowledge, double Score, IReadOnlyList<string> MatchReasons);

// ---------- Task context ----------

public sealed record TaskContextRequest(string Task, IReadOnlyList<string>? RepositoryHints = null, IReadOnlyList<string>? FileHints = null, int? MaxTokens = null);

public sealed record AffectedRepositoryDto(Guid Id, string Name, double Score, string Reason);

public sealed record TaskContextDto(
    string Task,
    IReadOnlyList<AffectedRepositoryDto> AffectedRepositories,
    IReadOnlyList<CodeHitDto> RelevantCode,
    IReadOnlyList<KnowledgeHitDto> Knowledge,
    IReadOnlyList<KnowledgeHitDto> Conventions,
    IReadOnlyList<KnowledgeHitDto> PriorSolutions,
    IReadOnlyList<KnowledgeHitDto> Decisions,
    IReadOnlyList<KnowledgeHitDto> KnownIssues,
    IReadOnlyList<RelationshipDto> Relationships,
    IReadOnlyList<string> Warnings,
    int EstimatedTokens,
    /// <summary>Compact markdown rendering intended for the agent (within the token budget).</summary>
    string Markdown);

// ---------- Graph / relationships ----------

public sealed record GraphNodeDto(Guid Id, string Key, GraphNodeKind Kind, string Name, Guid? RepositoryId, string? RepositoryName, IReadOnlyDictionary<string, string> Metadata, int Degree);
public sealed record GraphEdgeDto(Guid Id, Guid Source, Guid Target, GraphEdgeKind Kind, double Confidence, string? Evidence, string? EvidenceFilePath, Guid? ProducedByRepositoryId, bool CrossRepository);
public sealed record GraphDto(IReadOnlyList<GraphNodeDto> Nodes, IReadOnlyList<GraphEdgeDto> Edges);
public sealed record GraphQuery(IReadOnlyList<Guid>? RepositoryIds = null, IReadOnlyList<GraphNodeKind>? Kinds = null, string? Search = null, bool RepositoryLevelOnly = false, int MaxNodes = 1500);

/// <summary>Repository-to-repository relationship derived from the graph (e.g. A consumes endpoint exposed by B).</summary>
public sealed record RelationshipDto(
    Guid SourceRepositoryId, string SourceRepositoryName, Guid TargetRepositoryId, string TargetRepositoryName,
    string Kind, string Via, double Confidence, IReadOnlyList<string> Evidence);

// ---------- Impact ----------

public sealed record ImpactRequest(string Target, string? ChangeDescription = null, string? Repository = null, int MaxDepth = 3);
public sealed record ImpactItemDto(string NodeKey, string Name, GraphNodeKind Kind, Guid? RepositoryId, string? RepositoryName, int Depth, string Path, string? EvidenceFilePath);
public sealed record ImpactDto(
    string Target, IReadOnlyList<GraphNodeDto> MatchedNodes, IReadOnlyList<ImpactItemDto> Impacted,
    IReadOnlyList<AffectedRepositoryDto> AffectedRepositories, string RiskLevel,
    IReadOnlyList<KnowledgeHitDto> RelatedKnowledge, IReadOnlyList<CodeHitDto> RelatedCode, string Markdown);

// ---------- Overview / repository context ----------

public sealed record RepositorySummaryDto(
    Guid Id, string Name, RepositoryProvider Provider, string Source, string Branch, RepositoryStatus Status,
    string? Summary, string? Purpose, IReadOnlyDictionary<string, int> Languages, IReadOnlyList<string> Frameworks,
    int FileCount, int SymbolCount, string? LastIndexedCommit, DateTimeOffset? LastIndexedAt, string? LastError);

public sealed record SystemOverviewDto(
    Guid WorkspaceId, string WorkspaceName, IReadOnlyList<RepositorySummaryDto> Repositories,
    IReadOnlyList<RelationshipDto> Relationships, IReadOnlyDictionary<string, int> KnowledgeByType,
    IReadOnlyList<KnowledgeHitDto> KeyKnowledge, string Markdown);

public sealed record EndpointDto(
    Guid SymbolId, Guid RepositoryId, string RepositoryName, string Method, string Route, string FilePath,
    int Line, string? Handler, string? Signature, IReadOnlyList<string> RequestTypes, IReadOnlyList<string> ResponseTypes,
    IReadOnlyList<string> ConsumerRepositories);

public sealed record ContractTypeDto(string Name, string RepositoryName, string FilePath, int StartLine, string Definition);

public sealed record ApiContractDto(IReadOnlyList<EndpointDto> Endpoints, IReadOnlyList<ContractTypeDto> Types, string Markdown);

public sealed record DependencyDto(string Name, string Kind, string? Version, string? ProvidedByRepository, IReadOnlyList<string> Evidence);
public sealed record DependenciesDto(
    Guid RepositoryId, string RepositoryName, IReadOnlyList<DependencyDto> Packages, IReadOnlyList<RelationshipDto> DependsOn,
    IReadOnlyList<RelationshipDto> Dependents, IReadOnlyList<string> Databases, IReadOnlyList<string> ExternalServices, string Markdown);

public sealed record RepositoryContextDto(
    RepositorySummaryDto Repository, IReadOnlyList<string> EntryPoints, IReadOnlyList<string> ConfigFiles,
    IReadOnlyList<EndpointDto> Endpoints, DependenciesDto Dependencies, IReadOnlyList<KnowledgeHitDto> Knowledge, string Markdown);

// ---------- Learning ----------

public sealed record EvidenceInput(string? Repository, string? FilePath, int? StartLine = null, int? EndLine = null, string? Excerpt = null, string? Url = null, string? CommitSha = null);

public sealed record ProposeKnowledgeRequest(
    KnowledgeType Type, string Title, string Content, IReadOnlyList<string>? Tags = null,
    string? Repository = null, IReadOnlyList<EvidenceInput>? Evidence = null, double? Confidence = null,
    /// <summary>If set, proposes an update (new revision) of an existing entry.</summary>
    Guid? UpdatesEntryId = null);

public sealed record ProposeKnowledgeResult(Guid Id, KnowledgeStatus Status, string Message, Guid? DuplicateOfId = null, IReadOnlyList<string>? ValidationWarnings = null);

public sealed record TaskLearningRequest(
    string Task, string Summary, IReadOnlyList<ProposeKnowledgeRequest>? Learnings = null,
    IReadOnlyList<string>? RepositoriesTouched = null, IReadOnlyList<string>? FilesChanged = null,
    IReadOnlyList<Guid>? HelpfulKnowledgeIds = null, IReadOnlyList<Guid>? UnhelpfulKnowledgeIds = null);

public sealed record TaskLearningResult(IReadOnlyList<ProposeKnowledgeResult> Results, int FeedbackRecorded, string Message);

public sealed record FeedbackRequest(Guid? KnowledgeEntryId, Guid? SymbolId, bool Helpful, string? Comment = null, string? Task = null);

public sealed record ConflictReportRequest(Guid KnowledgeEntryId, ConflictKind Kind, string Description, Guid? OtherEntryId = null);

public sealed record ReviewRequest(string Action, string? Reason = null); // approve | reject | verify | dispute | invalidate | restore

public sealed record EditKnowledgeRequest(string Title, string Content, IReadOnlyList<string>? Tags, KnowledgeType? Type, string? Reason);

public sealed record ResolveConflictRequest(string Resolution, string Action); // keep-both | keep-entry | keep-other | merge | dismiss

public sealed record ConsolidationResultDto(int DuplicatesMerged, int ConflictsDetected, int MarkedOutdated, int Reverified, int RankUpdated, int GapsDetected, IReadOnlyList<string> Notes);

public sealed record LearningTimelineItemDto(DateTimeOffset At, string Kind, string Title, string? Actor, Guid? KnowledgeEntryId, string? Details);

public sealed record LearningStatsDto(
    int ProposedPending, int ActiveEntries, int Verified, int Outdated, int OpenConflicts, int ResolvedConflicts,
    int OpenGaps, int AgentContributions30d, double HelpfulRatio30d, int Retrievals30d,
    IReadOnlyList<TimeSeriesPointDto> KnowledgeGrowth, IReadOnlyList<TimeSeriesPointDto> FeedbackHelpful, IReadOnlyList<TimeSeriesPointDto> FeedbackUnhelpful);

public sealed record TimeSeriesPointDto(DateOnly Day, double Value);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);
