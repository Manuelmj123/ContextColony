using System.Text.RegularExpressions;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Indexing.Analysis;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ContextColony.Infrastructure.Indexing.Pipeline;

/// <summary>
/// Builds the <see cref="RepositoryProfile"/> — the "what is this repo" card agents read first.
/// Two sources are combined:
/// <list type="number">
/// <item>Facts that are <b>always recomputed from the database</b> (languages, config files, endpoint count, packages,
/// databases, integrations) so they stay exact under incremental indexing.</item>
/// <item>Analyzer hints (frameworks, entry points, README summary, provided packages) from the files analyzed in this run;
/// on incremental runs they are merged with the previous profile, filtered to files that still exist.</item>
/// </list>
/// Architecture style is a transparent heuristic over frameworks, endpoints, messaging and folder layout — a
/// starting point the knowledge layer (and humans) can refine.
/// </summary>
public sealed partial class ProfileBuilder(ColonyDbContext db, NpgsqlDataSource dataSource)
{
    public async Task<RepositoryProfile> BuildAsync(Repository repo, RepositoryProfile hints, bool incremental, CancellationToken ct)
    {
        var previous = repo.Profile ?? new RepositoryProfile();
        var files = await db.SourceFiles.AsNoTracking().Where(f => f.RepositoryId == repo.Id).Select(f => new { f.Path, f.Language }).ToListAsync(ct);
        var paths = files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var profile = new RepositoryProfile();

        foreach (var g in files.GroupBy(f => f.Language).OrderByDescending(g => g.Count()))
            profile.Languages[g.Key] = g.Count();

        profile.ConfigFiles = files.Select(f => f.Path).Where(IsConfigFile).OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p).Take(60).ToList();
        profile.HasDockerfile = files.Any(f => f.Language == "dockerfile");
        profile.EndpointCount = await db.CodeSymbols.CountAsync(s => s.RepositoryId == repo.Id && s.Kind == SymbolKind.Endpoint, ct);

        // graph-derived lists
        var (packages, databases, externals, topics) = await GraphListsAsync(repo, ct);
        profile.Packages = packages.Take(300).ToList();
        profile.ExternalIntegrations = Union(externals, incremental ? [] : hints.ExternalIntegrations).Take(100).ToList();

        // hint-derived lists
        var carry = incremental ? previous : new RepositoryProfile();
        profile.Frameworks = Union(hints.Frameworks, carry.Frameworks).Take(60).ToList();
        // named databases ("PostgreSQL: orders") subsume the bare engine hint ("PostgreSQL")
        var allDbs = Union(Union(databases, hints.Databases), carry.Databases).ToList();
        profile.Databases = allDbs.Where(d => d.Contains(": ") || !allDbs.Any(n => n.StartsWith(d + ": ", StringComparison.OrdinalIgnoreCase))).Take(40).ToList();
        profile.ProvidesPackages = Union(hints.ProvidesPackages, carry.ProvidesPackages).Take(100).ToList();
        profile.EntryPoints = Union(hints.EntryPoints, carry.EntryPoints.Where(e => StillExists(e, paths))).Take(40).ToList();
        profile.Summary = hints.Summary ?? (incremental ? previous.Summary : null);
        profile.Purpose = hints.Purpose ?? (incremental ? previous.Purpose : null);
        profile.Readme = hints.Readme.Count > 0 ? hints.Readme : incremental ? previous.Readme : [];
        if (!paths.Any(p => Regex.IsMatch(p, @"^readme(\.[a-z]+)?\.md$", RegexOptions.IgnoreCase)) && hints.Summary is null)
        {
            profile.Summary = null;
            profile.Purpose = null;
            profile.Readme = [];
        }
        profile.ArchitectureStyle = InferArchitecture(profile, paths, topics);
        profile.Summary ??= DefaultSummary(repo, profile);
        return profile;
    }

    private async Task<(List<string> Packages, List<string> Databases, List<string> Externals, (int Pub, int Sub) Topics)> GraphListsAsync(Repository repo, CancellationToken ct)
    {
        var packages = new List<string>();
        var databases = new List<string>();
        var externals = new List<string>();
        int pub = 0, sub = 0;
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT DISTINCT e.kind, n.kind, n.key, n.name, n.metadata->>'provider', e.confidence
            FROM graph_edges e JOIN graph_nodes n ON n.id = e.target_node_id
            WHERE e.workspace_id = @ws AND e.produced_by_repository_id = @repo AND n.kind IN (3, 6, 7, 8)
              AND (e.evidence IS NULL OR e.evidence NOT LIKE 'resolver:%')
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("ws", repo.WorkspaceId));
        cmd.Parameters.Add(new NpgsqlParameter<Guid>("repo", repo.Id));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var edge = (GraphEdgeKind)r.GetInt32(0);
            var kind = (GraphNodeKind)r.GetInt32(1);
            var key = r.GetString(2);
            var name = r.GetString(3);
            var provider = r.IsDBNull(4) ? null : r.GetString(4);
            var confidence = r.GetDouble(5);
            switch (kind)
            {
                case GraphNodeKind.Package when edge == GraphEdgeKind.DependsOn && confidence >= 0.9:
                    AnalysisKit.AddUnique(packages, key.StartsWith("package:", StringComparison.Ordinal) ? key[8..] : name);
                    break;
                case GraphNodeKind.Database:
                    AnalysisKit.AddUnique(databases, provider is null ? name : $"{provider}: {name}");
                    break;
                case GraphNodeKind.ExternalService:
                    AnalysisKit.AddUnique(externals, name);
                    break;
                case GraphNodeKind.Topic when edge == GraphEdgeKind.Publishes: pub++; break;
                case GraphNodeKind.Topic when edge == GraphEdgeKind.Subscribes: sub++; break;
            }
        }
        packages.Sort(StringComparer.OrdinalIgnoreCase);
        return (packages, databases, externals, (pub, sub));
    }

    private static IEnumerable<string> Union(IEnumerable<string> a, IEnumerable<string> b)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in a.Concat(b))
            if (!string.IsNullOrWhiteSpace(s) && seen.Add(s)) yield return s;
    }

    private static bool StillExists(string entry, HashSet<string> paths)
    {
        var path = entry.Split(':')[0].Trim();
        return !path.Contains('/') && !path.Contains('.') || paths.Contains(path) || entry.StartsWith("npm run", StringComparison.Ordinal) || entry.StartsWith("compose:", StringComparison.Ordinal);
    }

    public static bool IsConfigFile(string path)
    {
        var f = path[(path.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return f is "package.json" or "tsconfig.json" or "go.mod" or "pom.xml" or "build.gradle" or "build.gradle.kts" or "pyproject.toml" or "requirements.txt"
                   or "dockerfile" or "makefile" or "chart.yaml" or "global.json" or "nuget.config" or "directory.build.props" or "directory.packages.props"
                   or ".env.example" or "vite.config.ts" or "vite.config.js" or "next.config.js" or "next.config.mjs" or "angular.json" or "cargo.toml" or "gemfile"
               || f.EndsWith(".csproj") || f.EndsWith(".sln") || f.EndsWith(".slnx") || f.StartsWith("appsettings") || f.StartsWith("docker-compose") || f.StartsWith("compose.")
               || f.StartsWith("application") && (f.EndsWith(".yml") || f.EndsWith(".yaml") || f.EndsWith(".properties"))
               || f.EndsWith(".tf") || f.EndsWith(".bicep") || path.Contains(".github/workflows/") || f.StartsWith("azure-pipelines") || f == ".gitlab-ci.yml"
               || f.Contains("openapi") || f.Contains("swagger") || f.StartsWith("dockerfile");
    }

    /// <summary>Heuristic architecture label. Deliberately explainable: each clause comes from an observable signal.</summary>
    public static string? InferArchitecture(RepositoryProfile p, IReadOnlyCollection<string> paths, (int Pub, int Sub) topics)
    {
        bool Has(string fw) => p.Frameworks.Any(f => f.Equals(fw, StringComparison.OrdinalIgnoreCase));
        var parts = new List<string>();
        var hasApi = p.EndpointCount > 0;

        if (Has("Next.js")) parts.Add("Next.js web app");
        else if (Has("Angular")) parts.Add("Angular SPA");
        else if (Has("React") && !hasApi) parts.Add("React SPA");
        else if (Has("Vue")) parts.Add("Vue SPA");
        else if (Has("Svelte") || Has("SvelteKit")) parts.Add("Svelte app");
        else if (Has("Blazor WebAssembly")) parts.Add("Blazor WebAssembly app");

        if (hasApi)
        {
            if (Has("ASP.NET Core")) parts.Add(Has("Minimal APIs") && !Has("ASP.NET Core MVC") ? "ASP.NET Core Web API (minimal APIs)" : "ASP.NET Core Web API");
            else if (Has("FastAPI")) parts.Add("FastAPI service");
            else if (Has("Flask")) parts.Add("Flask service");
            else if (Has("Django")) parts.Add("Django application");
            else if (Has("NestJS")) parts.Add("NestJS API");
            else if (Has("Express") || Has("Fastify") || Has("Koa") || Has("Hono")) parts.Add($"Node.js API ({p.Frameworks.First(f => f is "Express" or "Fastify" or "Koa" or "Hono")})");
            else if (Has("Spring Boot") || Has("Spring MVC")) parts.Add("Spring Boot service");
            else if (Has("Gin") || Has("Echo") || Has("chi") || Has("Fiber") || Has("gorilla/mux") || Has("net/http")) parts.Add("Go HTTP service");
            else if (Has("Ktor")) parts.Add("Ktor service");
            else if (Has("OpenAPI")) parts.Add("HTTP API (OpenAPI contract)");
            else if (parts.Count == 0) parts.Add("HTTP API");
        }
        if (!hasApi && (Has("Background worker") || Has("Worker Service") || Has("Hosted services") || Has("Celery") || topics.Sub > 0 && topics.Pub >= 0 && parts.Count == 0))
            parts.Add("Background worker");
        if (topics.Pub + topics.Sub > 0) parts.Add(topics.Pub > 0 && topics.Sub > 0 ? "event-driven (publishes & consumes)" : topics.Pub > 0 ? "event publisher" : "event consumer");

        var segments = paths.SelectMany(path => path.Split('/').SkipLast(1)).Select(s => s.ToLowerInvariant()).ToHashSet();
        var layerNames = new (string Folder, string Label)[]
        {
            ("domain", "Domain"), ("application", "Application"), ("infrastructure", "Infrastructure"), ("api", "Api"), ("web", "Web"), ("presentation", "Presentation"),
            ("core", "Core"), ("persistence", "Persistence"),
        };
        var layers = layerNames.Where(l => segments.Any(s => s == l.Folder || s.EndsWith("." + l.Folder) || s.EndsWith("-" + l.Folder))).Select(l => l.Label).ToList();
        if (layers.Contains("Domain") && layers.Contains("Infrastructure") && (layers.Contains("Application") || layers.Contains("Core")))
            parts.Add($"Clean Architecture (layers: {string.Join(", ", layers)})");
        else if (segments.Contains("controllers") && segments.Contains("services") && (segments.Contains("repositories") || segments.Contains("data")))
            parts.Add("Layered (Controllers/Services/Repositories)");
        else if (segments.Contains("features") || segments.Contains("slices")) parts.Add("Vertical slices");
        else if (segments.Contains("cmd") && segments.Contains("internal")) parts.Add("Go standard layout (cmd/internal)");

        var dockerfiles = paths.Count(x => x.EndsWith("Dockerfile", StringComparison.OrdinalIgnoreCase));
        if (dockerfiles >= 3) parts.Add($"multi-service monorepo ({dockerfiles} Dockerfiles)");
        if (parts.Count == 0)
        {
            if (p.ProvidesPackages.Count > 0 && p.EntryPoints.Count == 0) parts.Add("Library / shared package");
            else if (p.Frameworks.Any(f => f is "Terraform" or "Bicep" or "Kubernetes" or "Helm")) parts.Add("Infrastructure as code");
            else if (p.Languages.Keys.All(l => l is "markdown" or "text" or "rst" or "asciidoc")) parts.Add("Documentation");
        }
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private static string DefaultSummary(Repository repo, RepositoryProfile p)
    {
        var langs = string.Join(", ", p.Languages.OrderByDescending(kv => kv.Value).Take(3).Select(kv => kv.Key));
        var style = p.ArchitectureStyle ?? "repository";
        return $"{repo.Name}: {style} ({langs}){(p.EndpointCount > 0 ? $", {p.EndpointCount} endpoints" : "")}.";
    }
}
