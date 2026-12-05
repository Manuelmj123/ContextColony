using System.Text.Json;
using ContextColony.Application.AI;
using ContextColony.Application.Contracts;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;

namespace ContextColony.Api.Contracts;

// API-only DTOs (shapes defined in docs/internal/TEAM_PLAN.md). Serialized camelCase, enums as strings.

// ---------- Setup & auth ----------
public sealed record SetupStatusDto(bool NeedsSetup, string Version);
public sealed record SetupRequest(string? Email, string? Password, string? DisplayName, string? WorkspaceName);
public sealed record LoginRequest(string? Email, string? Password);
public sealed record MeUserDto(Guid Id, string Email, string DisplayName, bool IsAdmin);
public sealed record MeWorkspaceDto(Guid Id, string Name, string Slug, WorkspaceRole Role);
public sealed record MeDto(MeUserDto User, IReadOnlyList<MeWorkspaceDto> Workspaces);

// ---------- System & settings ----------
public sealed record SystemInfoDto(string Version, string PublicUrl, string McpUrl, bool WorkersEnabled, string StdioCommand);
public sealed record AiTestRequest(AiOperation Operation, AiProviderConfig? Config);
public sealed record AiTestResultDto(bool Ok, string Message);
public sealed record CredentialDto(Guid Id, Guid? WorkspaceId, string Name, CredentialKind Kind, string? Hint, DateTimeOffset CreatedAt);
public sealed record CreateCredentialRequest(string? Name, CredentialKind Kind, string? Value, Guid? WorkspaceId);
public sealed record UserDto(Guid Id, string Email, string DisplayName, bool IsAdmin, DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt);

// ---------- Workspaces ----------
public sealed record WorkspaceDto(Guid Id, string Name, string Slug, string? Description, WorkspaceRole Role, WorkspaceSettings Settings, DateTimeOffset CreatedAt);
public sealed record CreateWorkspaceRequest(string? Name, string? Description);
public sealed record UpdateWorkspaceRequest(string? Name, string? Description, WorkspaceSettings? Settings);
public sealed record MemberDto(Guid UserId, string Email, string DisplayName, WorkspaceRole Role);
public sealed record AddMemberRequest(string? Email, string? DisplayName, string? Password, WorkspaceRole Role);
public sealed record UpdateMemberRequest(WorkspaceRole Role);
public sealed record AuditLogDto(Guid Id, ActorType ActorType, string Actor, string Action, string? TargetType, string? TargetId, JsonElement? Details, DateTimeOffset CreatedAt);

// ---------- Overview ----------
public sealed record IndexingHealthDto(Guid RepositoryId, string Name, RepositoryStatus Status, DateTimeOffset? LastIndexedAt, double? FreshnessHours, string? LastError);

public sealed record OverviewStatsDto(
    int Repositories, int ReadyRepositories, int Agents, int ActiveAgents24h, int Files, int Symbols, int KnowledgeEntries,
    IReadOnlyDictionary<string, int> KnowledgeByStatus, int CrossRepoRelationships, int GraphNodes, int GraphEdges,
    int OpenConflicts, int PendingReview, int Retrievals24h, int Retrievals7d, long TokensServed7d,
    decimal AiCostMonthUsd, decimal AiBudgetUsd, IReadOnlyList<IndexingHealthDto> IndexingHealth,
    IReadOnlyList<TimeSeriesPointDto> KnowledgeGrowth, IReadOnlyList<TimeSeriesPointDto> Contributions,
    IReadOnlyList<TimeSeriesPointDto> RetrievalActivity, IReadOnlyList<JobDto> RecentJobs);

// ---------- Repositories & jobs ----------
public sealed record CreateRepositoryRequest(string? Name, RepositoryProvider Provider, string? Source, string? Branch, string? Token, Guid? CredentialId, IndexingPolicy? Policy);
public sealed record UpdateRepositoryRequest(string? Branch, IndexingPolicy? Policy, string? Token, Guid? CredentialId);

public sealed record RepositoryDetailDto(
    RepositorySummaryDto Repository, RepositoryProfile Profile, IndexingPolicy Policy, string WebhookUrl, bool HasWebhookSecret,
    IReadOnlyList<JobDto> RecentJobs, IReadOnlyList<RelationshipDto> Relationships);

public sealed record WebhookSecretDto(string Secret, string Url);
public sealed record SourceFileDto(Guid Id, string Path, string Language, long SizeBytes, int LineCount, string CommitSha, bool SecretsRedacted, DateTimeOffset IndexedAt);
public sealed record SymbolListItemDto(Guid Id, SymbolKind Kind, string Name, string FullyQualifiedName, string FilePath, int StartLine, int EndLine, string? Signature);

public sealed record JobDto(
    Guid Id, Guid? RepositoryId, string? RepositoryName, JobKind Kind, JobStatus Status, JobTrigger Trigger, int Progress,
    string? Message, string? Error, int Attempts, JsonElement? Stats, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt);

// ---------- Knowledge ----------
public sealed record KnowledgeFeedbackRequest(bool Helpful, string? Comment);

// ---------- Search ----------
public sealed record CodeSearchBody(string? Query, int? Limit, IReadOnlyList<SymbolKind>? Kinds, IReadOnlyList<string>? Languages, IReadOnlyList<Guid>? RepositoryIds);
public sealed record KnowledgeSearchBody(string? Query, int? Limit, IReadOnlyList<KnowledgeType>? Types, bool? IncludeProposed, bool? IncludeOutdated);

// ---------- Agents ----------
public sealed record AgentDto(
    Guid Id, string Name, AgentKind Kind, string KeyPrefix, IReadOnlyList<string> Scopes, IReadOnlyList<Guid> RepositoryAllowList,
    bool Revoked, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt, int Invocations7d, int Contributions);

public sealed record CreateAgentRequest(string? Name, AgentKind Kind, IReadOnlyList<string>? Scopes, IReadOnlyList<Guid>? RepositoryAllowList);
public sealed record CreateAgentResponse(AgentDto Agent, string ApiKey);
public sealed record UpdateAgentRequest(string? Name, IReadOnlyList<string>? Scopes, IReadOnlyList<Guid>? RepositoryAllowList);

public sealed record ToolInvocationDto(
    Guid Id, Guid? AgentId, string? AgentName, string Channel, string Tool, string? Arguments, int ResultCount,
    int EstimatedTokens, int DurationMs, bool Success, string? Error, DateTimeOffset CreatedAt);

public sealed record ToolUsageDto(string Tool, int Count, double AvgDurationMs, double AvgTokens);

public sealed record AgentSetupDto(string ClaudeCodeHttp, string ClaudeCodeStdio, string CodexToml, string McpJson, string ClaudeMd);
