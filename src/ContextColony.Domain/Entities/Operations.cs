using ContextColony.Domain.Enums;

namespace ContextColony.Domain.Entities;

/// <summary>Durable, idempotent background job (Postgres-backed queue using SKIP LOCKED).</summary>
public class IndexingJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid? RepositoryId { get; set; }
    public JobKind Kind { get; set; }
    public JobStatus Status { get; set; } = JobStatus.Queued;
    public JobTrigger Trigger { get; set; }
    /// <summary>Unique among Queued/Running jobs, prevents duplicate work, e.g. "index:{repoId}".</summary>
    public string IdempotencyKey { get; set; } = "";
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; } = 3;
    public int Progress { get; set; } // 0..100
    public string? Message { get; set; }
    public string? Error { get; set; }
    /// <summary>JSON stats (files scanned/changed, symbols, knowledge created…).</summary>
    public string? Stats { get; set; }
    public string? FromCommit { get; set; }
    public string? ToCommit { get; set; }
    public string? LockedBy { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset RunAfter { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>Telemetry for MCP/REST retrieval calls; powers agent activity and retrieval effectiveness.</summary>
public class ToolInvocation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid? AgentId { get; set; }
    public Guid? UserId { get; set; }
    public string Channel { get; set; } = "mcp"; // mcp | rest | playground
    public string Tool { get; set; } = "";
    public string? Arguments { get; set; } // truncated JSON
    public int ResultCount { get; set; }
    public int EstimatedTokens { get; set; }
    public int DurationMs { get; set; }
    public bool Success { get; set; } = true;
    public string? Error { get; set; }
    public List<Guid> ReturnedKnowledgeIds { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class AiUsageRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? WorkspaceId { get; set; }
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public AiOperation Operation { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public decimal EstimatedCostUsd { get; set; }
    public bool CacheHit { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Response cache for AI calls (embeddings & completions), keyed by sha256 of provider+model+input.</summary>
public class AiCacheEntry
{
    public string Key { get; set; } = "";
    public AiOperation Operation { get; set; }
    public string Model { get; set; } = "";
    public string Value { get; set; } = ""; // JSON (float[] for embeddings, text otherwise)
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
