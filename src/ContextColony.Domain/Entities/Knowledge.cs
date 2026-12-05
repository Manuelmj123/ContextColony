using ContextColony.Domain.Enums;
using Pgvector;

namespace ContextColony.Domain.Entities;

/// <summary>A unit of collective engineering knowledge with full provenance.</summary>
public class KnowledgeEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    /// <summary>Primary repository (null = cross-repository / ecosystem level).</summary>
    public Guid? RepositoryId { get; set; }
    public KnowledgeType Type { get; set; }
    public string Title { get; set; } = "";
    public string Content { get; set; } = ""; // markdown
    public List<string> Tags { get; set; } = [];
    /// <summary>Other repositories this knowledge applies to.</summary>
    public List<Guid> RelatedRepositoryIds { get; set; } = [];
    public KnowledgeStatus Status { get; set; } = KnowledgeStatus.Proposed;
    public KnowledgeOrigin Origin { get; set; }
    public VerificationStatus Verification { get; set; } = VerificationStatus.Unverified;
    public double Confidence { get; set; } = 0.5;
    public int Version { get; set; } = 1;
    /// <summary>Stable key for deterministic (Extracted) entries so re-indexing updates instead of duplicating, e.g. "repo-overview:{repoId}".</summary>
    public string? SourceKey { get; set; }
    public string ContentHash { get; set; } = "";
    public Guid? SupersededById { get; set; }
    public Guid? MergedIntoId { get; set; }
    public string CreatedBy { get; set; } = "system";
    public ActorType CreatedByType { get; set; } = ActorType.System;
    public Guid? CreatedByAgentId { get; set; }
    public string? ReviewedBy { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastValidatedAt { get; set; }
    // Usage / learning signals
    public int RetrievalCount { get; set; }
    public int UsefulCount { get; set; }
    public int NotUsefulCount { get; set; }
    /// <summary>Learned ranking multiplier (1.0 neutral), derived from feedback/usage.</summary>
    public double RankBoost { get; set; } = 1.0;
    public DateTimeOffset? LastRetrievedAt { get; set; }
    public Vector? Embedding { get; set; }
    public string? EmbeddingModel { get; set; }
    public List<KnowledgeEvidence> Evidence { get; set; } = [];
    // SearchVector is a generated tsvector column (shadow property) – see DbContext.
}

/// <summary>Supporting evidence (provenance) for a knowledge entry.</summary>
public class KnowledgeEvidence
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid KnowledgeEntryId { get; set; }
    public Guid? RepositoryId { get; set; }
    public string? FilePath { get; set; }
    public string? CommitSha { get; set; }
    public int? StartLine { get; set; }
    public int? EndLine { get; set; }
    public Guid? SymbolId { get; set; }
    public string? Excerpt { get; set; }
    /// <summary>Hash of the referenced file content when captured; mismatch triggers re-evaluation.</summary>
    public string? FileContentHash { get; set; }
    public string? Url { get; set; } // e.g. PR link
    public bool Verified { get; set; } // file/symbol confirmed to exist in index
    public DateTimeOffset CapturedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Immutable history of a knowledge entry.</summary>
public class KnowledgeRevision
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid KnowledgeEntryId { get; set; }
    public int Version { get; set; }
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public KnowledgeStatus Status { get; set; }
    public VerificationStatus Verification { get; set; }
    public double Confidence { get; set; }
    public string ChangedBy { get; set; } = "";
    public string? ChangeReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class KnowledgeFeedback
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid? KnowledgeEntryId { get; set; }
    public Guid? SymbolId { get; set; }
    public bool Helpful { get; set; }
    public string? Comment { get; set; }
    public string? TaskDescription { get; set; }
    public string Actor { get; set; } = "";
    public ActorType ActorType { get; set; }
    public Guid? AgentId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class KnowledgeConflict
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid KnowledgeEntryId { get; set; }
    public Guid? OtherEntryId { get; set; }
    public ConflictKind Kind { get; set; }
    public ConflictStatus Status { get; set; } = ConflictStatus.Open;
    public string Description { get; set; } = "";
    public string ReportedBy { get; set; } = "";
    public ActorType ReportedByType { get; set; }
    public string? Resolution { get; set; }
    public string? ResolvedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ResolvedAt { get; set; }
}

/// <summary>A question the platform could not answer well — drives gap detection.</summary>
public class KnowledgeGap
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public string Query { get; set; } = "";
    public string NormalizedQuery { get; set; } = "";
    public int Occurrences { get; set; } = 1;
    public double BestScore { get; set; }
    public GapStatus Status { get; set; } = GapStatus.Open;
    public DateTimeOffset FirstSeenAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
}
