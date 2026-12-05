using System.Text.Json;
using ContextColony.Application.Abstractions;
using ContextColony.Domain.Entities;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NpgsqlTypes;

namespace ContextColony.Infrastructure.Persistence;

/// <summary>
/// Single PostgreSQL database for metadata, code index, knowledge, graph and job queue.
/// Naming: snake_case tables/columns (EFCore.NamingConventions) so raw SQL stays readable,
/// e.g. <c>SELECT id, name FROM code_symbols WHERE workspace_id = @ws</c>.
/// Full-text: generated <c>search_vector</c> tsvector columns on code_symbols and knowledge_entries.
/// Vectors: pgvector <c>embedding vector</c> (dimension-agnostic; compare only rows with same embedding_model).
/// </summary>
public class ColonyDbContext(DbContextOptions<ColonyDbContext> options) : DbContext(options), IColonyDbContext, IDataProtectionKeyContext
{
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<User> Users => Set<User>();
    public DbSet<WorkspaceMember> WorkspaceMembers => Set<WorkspaceMember>();
    public DbSet<Credential> Credentials => Set<Credential>();
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();
    public DbSet<Repository> Repositories => Set<Repository>();
    public DbSet<SourceFile> SourceFiles => Set<SourceFile>();
    public DbSet<CodeSymbol> CodeSymbols => Set<CodeSymbol>();
    public DbSet<KnowledgeEntry> KnowledgeEntries => Set<KnowledgeEntry>();
    public DbSet<KnowledgeEvidence> KnowledgeEvidence => Set<KnowledgeEvidence>();
    public DbSet<KnowledgeRevision> KnowledgeRevisions => Set<KnowledgeRevision>();
    public DbSet<KnowledgeFeedback> KnowledgeFeedback => Set<KnowledgeFeedback>();
    public DbSet<KnowledgeConflict> KnowledgeConflicts => Set<KnowledgeConflict>();
    public DbSet<KnowledgeGap> KnowledgeGaps => Set<KnowledgeGap>();
    public DbSet<GraphNode> GraphNodes => Set<GraphNode>();
    public DbSet<GraphEdge> GraphEdges => Set<GraphEdge>();
    public DbSet<IndexingJob> Jobs => Set<IndexingJob>();
    public DbSet<ToolInvocation> ToolInvocations => Set<ToolInvocation>();
    public DbSet<AiUsageRecord> AiUsage => Set<AiUsageRecord>();
    public DbSet<AiCacheEntry> AiCache => Set<AiCacheEntry>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasPostgresExtension("vector");
        b.HasPostgresExtension("pg_trgm");

        b.Entity<Workspace>(e =>
        {
            e.HasIndex(x => x.Slug).IsUnique();
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Slug).HasMaxLength(100);
            Jsonb(e.Property(x => x.Settings));
        });

        b.Entity<User>(e =>
        {
            e.HasIndex(x => x.Email).IsUnique();
            e.Property(x => x.Email).HasMaxLength(320);
        });

        b.Entity<WorkspaceMember>(e =>
        {
            e.HasKey(x => new { x.WorkspaceId, x.UserId });
            e.HasOne(x => x.Workspace).WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Credential>(e => e.HasIndex(x => x.WorkspaceId));

        b.Entity<Agent>(e =>
        {
            e.HasIndex(x => x.ApiKeyHash).IsUnique();
            e.HasIndex(x => x.WorkspaceId);
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<AuditLog>(e =>
        {
            e.HasIndex(x => new { x.WorkspaceId, x.CreatedAt });
            e.Property(x => x.Details).HasColumnType("jsonb");
        });

        b.Entity<SystemSetting>(e => { e.HasKey(x => x.Key); e.Property(x => x.Value).HasColumnType("jsonb"); });

        b.Entity<Repository>(e =>
        {
            e.HasIndex(x => new { x.WorkspaceId, x.Name }).IsUnique();
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            Jsonb(e.Property(x => x.Policy));
            Jsonb(e.Property(x => x.Profile));
        });

        b.Entity<SourceFile>(e =>
        {
            e.HasIndex(x => new { x.RepositoryId, x.Path }).IsUnique();
            e.HasIndex(x => x.WorkspaceId);
            e.HasOne<Repository>().WithMany().HasForeignKey(x => x.RepositoryId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CodeSymbol>(e =>
        {
            e.HasIndex(x => new { x.WorkspaceId, x.RepositoryId });
            e.HasIndex(x => x.FileId);
            e.HasIndex(x => new { x.WorkspaceId, x.Kind });
            e.HasIndex(x => x.Name).HasMethod("gin").HasOperators("gin_trgm_ops");
            e.HasOne<Repository>().WithMany().HasForeignKey(x => x.RepositoryId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<SourceFile>().WithMany().HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Embedding).HasColumnType("vector");
            Jsonb(e.Property(x => x.Metadata));
            e.Property<NpgsqlTsVector>("SearchVector")
                .HasComputedColumnSql(
                    "setweight(to_tsvector('simple', coalesce(name,'') || ' ' || regexp_replace(coalesce(name,''), '([a-z0-9])([A-Z])', '\\1 \\2', 'g')), 'A') || " +
                    "setweight(to_tsvector('simple', regexp_replace(coalesce(fully_qualified_name,'') || ' ' || coalesce(signature,''), '[._:/<>(),]', ' ', 'g')), 'B') || " +
                    "setweight(to_tsvector('english', coalesce(summary,'') || ' ' || coalesce(doc_comment,'')), 'B') || " +
                    "setweight(to_tsvector('english', left(coalesce(content,''), 20000)), 'C')", stored: true);
            e.HasIndex("SearchVector").HasMethod("gin");
        });

        b.Entity<KnowledgeEntry>(e =>
        {
            e.HasIndex(x => new { x.WorkspaceId, x.Status, x.Type });
            e.HasIndex(x => new { x.WorkspaceId, x.SourceKey });
            e.HasIndex(x => new { x.WorkspaceId, x.ContentHash });
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Repository>().WithMany().HasForeignKey(x => x.RepositoryId).OnDelete(DeleteBehavior.SetNull);
            e.HasMany(x => x.Evidence).WithOne().HasForeignKey(x => x.KnowledgeEntryId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Embedding).HasColumnType("vector");
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property<NpgsqlTsVector>("SearchVector")
                .HasComputedColumnSql(
                    "setweight(to_tsvector('english', coalesce(title,'')), 'A') || " +
                    "setweight(to_tsvector('simple', regexp_replace(coalesce(title,''), '([a-z0-9])([A-Z])', '\\1 \\2', 'g')), 'A') || " +
                    "setweight(to_tsvector('english', left(coalesce(content,''), 50000)), 'B')", stored: true);
            e.HasIndex("SearchVector").HasMethod("gin");
        });

        b.Entity<KnowledgeEvidence>(e =>
        {
            e.HasIndex(x => new { x.RepositoryId, x.FilePath });
            e.HasIndex(x => x.KnowledgeEntryId);
        });

        b.Entity<KnowledgeRevision>(e =>
        {
            e.HasIndex(x => new { x.KnowledgeEntryId, x.Version });
            e.HasOne<KnowledgeEntry>().WithMany().HasForeignKey(x => x.KnowledgeEntryId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<KnowledgeFeedback>(e =>
        {
            e.HasIndex(x => new { x.WorkspaceId, x.CreatedAt });
            e.HasIndex(x => x.KnowledgeEntryId);
        });

        b.Entity<KnowledgeConflict>(e =>
        {
            e.HasIndex(x => new { x.WorkspaceId, x.Status });
            e.HasOne<KnowledgeEntry>().WithMany().HasForeignKey(x => x.KnowledgeEntryId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<KnowledgeGap>(e => e.HasIndex(x => new { x.WorkspaceId, x.NormalizedQuery }).IsUnique());

        b.Entity<GraphNode>(e =>
        {
            e.HasIndex(x => new { x.WorkspaceId, x.Key }).IsUnique();
            e.HasIndex(x => x.RepositoryId);
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            Jsonb(e.Property(x => x.Metadata));
        });

        b.Entity<GraphEdge>(e =>
        {
            e.HasIndex(x => new { x.WorkspaceId, x.SourceNodeId });
            e.HasIndex(x => new { x.WorkspaceId, x.TargetNodeId });
            e.HasIndex(x => x.ProducedByRepositoryId);
            e.HasIndex(x => new { x.SourceNodeId, x.TargetNodeId, x.Kind, x.ProducedByRepositoryId }).IsUnique();
            e.HasOne<GraphNode>().WithMany().HasForeignKey(x => x.SourceNodeId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<GraphNode>().WithMany().HasForeignKey(x => x.TargetNodeId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<IndexingJob>(e =>
        {
            e.ToTable("jobs");
            e.HasIndex(x => new { x.Status, x.RunAfter });
            e.HasIndex(x => new { x.WorkspaceId, x.CreatedAt });
            // Only one active job per idempotency key.
            e.HasIndex(x => x.IdempotencyKey).IsUnique().HasFilter("status IN (0, 1)");
            e.Property(x => x.Stats).HasColumnType("jsonb");
        });

        b.Entity<ToolInvocation>(e =>
        {
            e.HasIndex(x => new { x.WorkspaceId, x.CreatedAt });
            e.HasIndex(x => x.AgentId);
        });

        b.Entity<AiUsageRecord>(e =>
        {
            e.ToTable("ai_usage");
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.EstimatedCostUsd).HasPrecision(18, 6);
        });

        b.Entity<AiCacheEntry>(e => { e.ToTable("ai_cache"); e.HasKey(x => x.Key); });
    }

    /// <summary>Map a POCO/collection property to jsonb with value comparison so EF detects in-place mutations.</summary>
    private static void Jsonb<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<T> p) where T : class
    {
        p.HasColumnType("jsonb").HasConversion(new ValueConverter<T, string>(
            v => JsonSerializer.Serialize(v, Json),
            v => JsonSerializer.Deserialize<T>(v, Json)!),
            new ValueComparer<T>(
                (a, c) => JsonSerializer.Serialize(a, Json) == JsonSerializer.Serialize(c, Json),
                v => JsonSerializer.Serialize(v, Json).GetHashCode(),
                v => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(v, Json), Json)!));
    }
}
