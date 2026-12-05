using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace ContextColony.Application.Abstractions;

/// <summary>EF Core unit of work over the colony database (implemented in Infrastructure).</summary>
public interface IColonyDbContext
{
    DbSet<Workspace> Workspaces { get; }
    DbSet<User> Users { get; }
    DbSet<WorkspaceMember> WorkspaceMembers { get; }
    DbSet<Credential> Credentials { get; }
    DbSet<Agent> Agents { get; }
    DbSet<AuditLog> AuditLogs { get; }
    DbSet<SystemSetting> SystemSettings { get; }
    DbSet<Repository> Repositories { get; }
    DbSet<SourceFile> SourceFiles { get; }
    DbSet<CodeSymbol> CodeSymbols { get; }
    DbSet<KnowledgeEntry> KnowledgeEntries { get; }
    DbSet<KnowledgeEvidence> KnowledgeEvidence { get; }
    DbSet<KnowledgeRevision> KnowledgeRevisions { get; }
    DbSet<KnowledgeFeedback> KnowledgeFeedback { get; }
    DbSet<KnowledgeConflict> KnowledgeConflicts { get; }
    DbSet<KnowledgeGap> KnowledgeGaps { get; }
    DbSet<GraphNode> GraphNodes { get; }
    DbSet<GraphEdge> GraphEdges { get; }
    DbSet<IndexingJob> Jobs { get; }
    DbSet<ToolInvocation> ToolInvocations { get; }
    DbSet<AiUsageRecord> AiUsage { get; }
    DbSet<AiCacheEntry> AiCache { get; }
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Who is performing an operation, and what they may see. Passed explicitly into services so the
/// same rules apply for REST, MCP (HTTP + stdio) and background workers.
/// </summary>
public sealed record ActorContext(
    ActorType Type,
    string Name,
    Guid WorkspaceId,
    Guid? UserId = null,
    Guid? AgentId = null,
    AgentScopes Scopes = AgentScopes.Read,
    WorkspaceRole Role = WorkspaceRole.Viewer,
    IReadOnlyList<Guid>? AllowedRepositoryIds = null)
{
    public bool CanRead => Scopes.HasFlag(AgentScopes.Read) || Type is ActorType.User or ActorType.System;
    public bool CanContribute => Scopes.HasFlag(AgentScopes.Contribute) || (Type == ActorType.User && Role >= WorkspaceRole.Contributor) || Type == ActorType.System;
    public bool CanReview => Scopes.HasFlag(AgentScopes.Review) || (Type == ActorType.User && Role >= WorkspaceRole.Maintainer) || Type == ActorType.System;
    public bool CanAdminister => (Type == ActorType.User && Role >= WorkspaceRole.Admin) || Type == ActorType.System;

    /// <summary>True if the actor may access the given repository (null repository = workspace-level).</summary>
    public bool CanAccessRepository(Guid? repositoryId) =>
        repositoryId is null || AllowedRepositoryIds is null || AllowedRepositoryIds.Count == 0 || AllowedRepositoryIds.Contains(repositoryId.Value);

    public static ActorContext System(Guid workspaceId) =>
        new(ActorType.System, "system", workspaceId, Scopes: AgentScopes.Read | AgentScopes.Contribute | AgentScopes.Review, Role: WorkspaceRole.Admin);
}

/// <summary>Real-time event fan-out (SignalR in the API; Postgres NOTIFY bridges worker processes).</summary>
public interface IEventPublisher
{
    Task PublishAsync(Guid? workspaceId, string eventType, object payload, CancellationToken ct = default);
}

public static class ColonyEvents
{
    public const string JobUpdated = "job.updated";
    public const string RepositoryUpdated = "repository.updated";
    public const string KnowledgeChanged = "knowledge.changed";
    public const string ConflictChanged = "conflict.changed";
    public const string AgentActivity = "agent.activity";
    public const string StatsChanged = "stats.changed";
}

/// <summary>Symmetric encryption for stored secrets (ASP.NET Data Protection).</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);
    string Unprotect(string ciphertext);
}

public interface IAuditLogger
{
    Task LogAsync(ActorContext? actor, string action, string? targetType = null, string? targetId = null, object? details = null, CancellationToken ct = default);
}
