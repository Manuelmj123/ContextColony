using ContextColony.Domain.Enums;
using Pgvector;

namespace ContextColony.Domain.Entities;

public class Repository
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public string Name { get; set; } = "";
    public RepositoryProvider Provider { get; set; }
    /// <summary>Clone URL for remote providers, absolute path (inside the container) for Local.</summary>
    public string Source { get; set; } = "";
    public string Branch { get; set; } = "main";
    public Guid? CredentialId { get; set; }
    public RepositoryStatus Status { get; set; } = RepositoryStatus.Pending;
    public string? LastIndexedCommit { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public DateTimeOffset? LastIndexedAt { get; set; }
    public string? LastError { get; set; }
    public IndexingPolicy Policy { get; set; } = new();
    public RepositoryProfile Profile { get; set; } = new();
    public int FileCount { get; set; }
    public int SymbolCount { get; set; }
    /// <summary>Encrypted webhook secret (Data Protection); null = webhooks disabled.</summary>
    public string? WebhookSecretEncrypted { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Stored as jsonb.</summary>
public class IndexingPolicy
{
    public List<string> IncludeGlobs { get; set; } = [];
    public List<string> ExcludeGlobs { get; set; } =
        ["**/node_modules/**", "**/bin/**", "**/obj/**", "**/dist/**", "**/build/**", "**/.git/**",
         "**/vendor/**", "**/*.min.js", "**/*.lock", "**/package-lock.json", "**/.venv/**", "**/__pycache__/**"];
    public int MaxFileSizeKb { get; set; } = 512;
    public bool AutoSync { get; set; } = true;
    public int SyncIntervalMinutes { get; set; } = 30;
    public bool SecretDetection { get; set; } = true;
    /// <summary>Use LLM to summarize symbols/files (only if a provider is configured and allowed).</summary>
    public bool AiSummaries { get; set; } = false;
}

/// <summary>Auto-discovered repository characteristics. Stored as jsonb.</summary>
public class RepositoryProfile
{
    public string? Summary { get; set; }
    public string? Purpose { get; set; }
    public string? ArchitectureStyle { get; set; }
    public Dictionary<string, int> Languages { get; set; } = []; // language -> file count
    public List<string> Frameworks { get; set; } = [];
    public List<string> EntryPoints { get; set; } = [];
    public List<string> ConfigFiles { get; set; } = [];
    public List<string> Packages { get; set; } = []; // declared dependencies "npm:react"
    public List<string> ProvidesPackages { get; set; } = []; // packages this repo publishes
    public List<string> Databases { get; set; } = [];
    public List<string> ExternalIntegrations { get; set; } = [];
    public int EndpointCount { get; set; }
    public bool HasDockerfile { get; set; }
    public List<string> Readme { get; set; } = []; // first meaningful README lines
}

public class SourceFile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid RepositoryId { get; set; }
    public string Path { get; set; } = ""; // repo-relative, forward slashes
    public string Language { get; set; } = "";
    public string ContentHash { get; set; } = ""; // sha256 hex of content
    public long SizeBytes { get; set; }
    public int LineCount { get; set; }
    public string CommitSha { get; set; } = "";
    public bool SecretsRedacted { get; set; }
    public DateTimeOffset IndexedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A structural code unit (class, function, endpoint, table...). The retrieval chunk for code.</summary>
public class CodeSymbol
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkspaceId { get; set; }
    public Guid RepositoryId { get; set; }
    public Guid FileId { get; set; }
    public string FilePath { get; set; } = "";
    public string Language { get; set; } = "";
    public SymbolKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string FullyQualifiedName { get; set; } = "";
    public string? Signature { get; set; }
    public string? ParentName { get; set; }
    public int StartLine { get; set; }
    public int EndLine { get; set; }
    /// <summary>Source text of the unit (secrets redacted, capped in size).</summary>
    public string Content { get; set; } = "";
    public string? DocComment { get; set; }
    public string? Summary { get; set; }
    /// <summary>Kind-specific data: http method, route, table name, etc.</summary>
    public Dictionary<string, string> Metadata { get; set; } = [];
    public string CommitSha { get; set; } = "";
    public Vector? Embedding { get; set; }
    public string? EmbeddingModel { get; set; }
    public DateTimeOffset IndexedAt { get; set; } = DateTimeOffset.UtcNow;
    // SearchVector is a generated tsvector column (shadow property) – see DbContext.
}
