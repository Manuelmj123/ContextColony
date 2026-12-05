using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;

namespace ContextColony.Application.Indexing;

// ---------------- Git ----------------

public sealed record CheckoutInfo(string LocalPath, string HeadSha, string Branch);
public enum FileChangeType { Added, Modified, Deleted, Renamed }
public sealed record FileChange(FileChangeType Type, string Path, string? OldPath = null);
public sealed record CommitInfo(string Sha, string Author, DateTimeOffset Date, string Subject, string Body, bool IsMerge, IReadOnlyList<string> Files);

/// <summary>Git access via the git CLI. Never executes repository code (hooks disabled).</summary>
public interface IGitService
{
    /// <summary>Clone or fetch+reset the repository's configured branch into the local cache (or validate a Local path).</summary>
    Task<CheckoutInfo> SyncAsync(Repository repository, CancellationToken ct);
    Task<IReadOnlyList<FileChange>> GetChangesAsync(string localPath, string fromSha, string toSha, CancellationToken ct);
    Task<IReadOnlyList<string>> ListFilesAsync(string localPath, CancellationToken ct);
    Task<IReadOnlyList<CommitInfo>> GetCommitsAsync(string localPath, string? sinceSha, string toSha, int max, CancellationToken ct);
}

// ---------------- Analysis ----------------

public sealed record SourceDocument(string Path, string Language, string Content);

public sealed record ExtractedSymbol(
    SymbolKind Kind,
    string Name,
    string FullyQualifiedName,
    int StartLine,
    int EndLine,
    string Content,
    string? Signature = null,
    string? ParentName = null,
    string? DocComment = null,
    Dictionary<string, string>? Metadata = null);

/// <summary>
/// A relationship discovered in code. SourceKey null means "this repository".
/// Keys are built with <see cref="GraphKeys"/> so facts from different repositories meet at the same node.
/// </summary>
public sealed record GraphFact(
    string? SourceKey,
    GraphNodeKind SourceKind,
    string? SourceName,
    GraphEdgeKind Edge,
    string TargetKey,
    GraphNodeKind TargetKind,
    string TargetName,
    double Confidence = 1.0,
    int? Line = null,
    string? Evidence = null,
    Dictionary<string, string>? TargetMetadata = null);

public sealed class AnalysisResult
{
    public List<ExtractedSymbol> Symbols { get; } = [];
    public List<GraphFact> Facts { get; } = [];
    /// <summary>Profile hints (frameworks, packages, entry points…) merged into RepositoryProfile.</summary>
    public RepositoryProfile ProfileHints { get; } = new();
    public static AnalysisResult Empty => new();
}

/// <summary>Language/format analyzer. Must be pure: no I/O, no code execution. Extensibility point for contributors.</summary>
public interface ILanguageAnalyzer
{
    string Name { get; }
    bool CanAnalyze(SourceDocument document);
    AnalysisResult Analyze(SourceDocument document);
}

public sealed record SecretFinding(string Rule, int Line, string Preview);
public sealed record SecretScanResult(string RedactedContent, IReadOnlyList<SecretFinding> Findings);

public interface ISecretScanner
{
    SecretScanResult Scan(string path, string content);
    /// <summary>True for files that should never be indexed (.env, private keys, credentials...).</summary>
    bool IsSensitiveFile(string path);
}

public interface ILanguageDetector
{
    /// <summary>Returns language id ("csharp","typescript","python",...) or null for unsupported/binary files.</summary>
    string? Detect(string path);
}

// ---------------- Jobs ----------------

public interface IJobQueue
{
    /// <summary>Enqueue a job. If a Queued/Running job with the same idempotency key exists, it is returned instead.</summary>
    Task<IndexingJob> EnqueueAsync(Guid workspaceId, Guid? repositoryId, JobKind kind, JobTrigger trigger, string idempotencyKey, DateTimeOffset? runAfter = null, CancellationToken ct = default);
    Task<bool> CancelAsync(Guid jobId, CancellationToken ct = default);
}

public interface IJobProgress
{
    Task ReportAsync(int percent, string message, CancellationToken ct = default);
}

public sealed record JobResult(bool Success, string? Message = null, object? Stats = null);

/// <summary>Executes one kind of job. Handlers must be idempotent (safe to re-run after a crash).</summary>
public interface IJobHandler
{
    JobKind Kind { get; }
    Task<JobResult> ExecuteAsync(IndexingJob job, IJobProgress progress, CancellationToken ct);
}

public static class JobKeys
{
    public static string Index(Guid repositoryId) => $"index:{repositoryId}";
    public static string Consolidate(Guid workspaceId) => $"consolidate:{workspaceId}";
    public static string Reevaluate(Guid workspaceId) => $"reevaluate:{workspaceId}";
    public static string Embed(Guid workspaceId) => $"embed:{workspaceId}";
    public static string Summarize(Guid repositoryId) => $"summarize:{repositoryId}";
}
