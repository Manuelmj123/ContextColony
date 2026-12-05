using ContextColony.Domain.Enums;

namespace ContextColony.Domain.Entities;

/// <summary>An isolated software ecosystem (organization/product). All data is workspace-scoped.</summary>
public class Workspace
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "";
    public string? Description { get; set; }
    public WorkspaceSettings Settings { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Stored as jsonb.</summary>
public class WorkspaceSettings
{
    public ReviewPolicy ReviewPolicy { get; set; } = ReviewPolicy.AutoAcceptWithEvidence;
    /// <summary>Minimum confidence for agent contributions to be auto-accepted.</summary>
    public double AutoAcceptMinConfidence { get; set; } = 0.7;
    /// <summary>Default max tokens returned by get_task_context and similar tools.</summary>
    public int DefaultContextTokenBudget { get; set; } = 6000;
    /// <summary>Days to keep tool invocation / usage telemetry. 0 = forever.</summary>
    public int TelemetryRetentionDays { get; set; } = 90;
    /// <summary>Days to keep rejected/merged knowledge before purge. 0 = forever.</summary>
    public int RejectedKnowledgeRetentionDays { get; set; } = 180;
    /// <summary>Explicit opt-in: allow source code to be sent to external (non-local) AI providers.</summary>
    public bool AllowSourceToExternalProviders { get; set; }
    public int ConsolidationIntervalMinutes { get; set; } = 60;
}

public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public bool IsAdmin { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastLoginAt { get; set; }
}

public class WorkspaceMember
{
    public Guid WorkspaceId { get; set; }
    public Guid UserId { get; set; }
    public WorkspaceRole Role { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Workspace? Workspace { get; set; }
    public User? User { get; set; }
}

/// <summary>Encrypted secret (git token, AI api key). Value encrypted with ASP.NET Data Protection.</summary>
public class Credential
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? WorkspaceId { get; set; } // null = global (e.g. AI provider keys)
    public string Name { get; set; } = "";
    public CredentialKind Kind { get; set; }
    public string EncryptedValue { get; set; } = "";
    public string? Hint { get; set; } // last 4 chars for display
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Registered agent identity with API key (hash only stored).</summary>
public class Agent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public string Name { get; set; } = "";
    public AgentKind Kind { get; set; }
    public string ApiKeyHash { get; set; } = "";
    public string KeyPrefix { get; set; } = ""; // first chars shown in UI, e.g. "cc_ab12"
    public AgentScopes Scopes { get; set; } = AgentScopes.Read;
    /// <summary>Empty = all repositories in the workspace.</summary>
    public List<Guid> RepositoryAllowList { get; set; } = [];
    public Guid? CreatedByUserId { get; set; }
    public bool Revoked { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastSeenAt { get; set; }
}

public class AuditLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? WorkspaceId { get; set; }
    public ActorType ActorType { get; set; }
    public string Actor { get; set; } = ""; // user email / agent name / "system"
    public Guid? ActorId { get; set; }
    public string Action { get; set; } = ""; // e.g. "repository.create", "knowledge.approve"
    public string? TargetType { get; set; }
    public string? TargetId { get; set; }
    public string? Details { get; set; } // JSON text
    public string? IpAddress { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Key/value system configuration (AI providers etc.), value is JSON.</summary>
public class SystemSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "{}";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
