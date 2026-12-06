using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using static ContextColony.Infrastructure.Indexing.Analysis.AnalysisKit;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>Helpers shared by manifest/config analyzers.</summary>
public static partial class ManifestKit
{
    public static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 128 };

    public static JsonDocument? TryParseJson(string text)
    {
        try { return JsonDocument.Parse(text, JsonOptions); }
        catch (JsonException) { return null; }
    }

    /// <summary>Safe XML parsing: DTDs prohibited and no resolver (XXE-proof) — manifests are untrusted input.</summary>
    public static XDocument? TryParseXml(string text)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 20_000_000 });
            return XDocument.Load(reader, LoadOptions.SetLineInfo);
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            return null;
        }
    }

    public static int LineOf(string text, string needle, int fallback = 1)
    {
        var idx = text.IndexOf(needle, StringComparison.Ordinal);
        return idx < 0 ? fallback : text.AsSpan(0, idx).Count('\n') + 1;
    }

    public static int XmlLine(XObject o) => o is IXmlLineInfo li && li.HasLineInfo() ? li.LineNumber : 1;

    public static ExtractedSymbol ConfigSymbol(SourceDocument doc, string configKind, Dictionary<string, string>? meta = null, string? signature = null)
    {
        meta ??= [];
        meta["configKind"] = configKind;
        var lineCount = doc.Content.Count(c => c == '\n') + 1;
        var name = FileName(doc.Path);
        return new ExtractedSymbol(SymbolKind.Configuration, name, doc.Path, 1, lineCount, Cap(doc.Content), signature ?? $"{configKind}: {doc.Path}", null, null, meta);
    }

    public static string ElementName(XElement e) => e.Name.LocalName;

    public static string? Child(XElement e, string name) =>
        e.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value.Trim() is { Length: > 0 } v ? v : e.Attribute(name)?.Value;

    /// <summary>
    /// Parses ADO.NET-style (<c>Host=..;Database=..</c>) and URI-style (<c>postgres://u:p@host/db</c>, <c>jdbc:...</c>) connection
    /// strings into a database identity. Passwords are never returned (they are already redacted by the secret scanner anyway).
    /// </summary>
    public static (string Name, string Provider, string? Host)? ParseConnectionString(string value)
    {
        var v = value.Trim();
        if (v.StartsWith("jdbc:", StringComparison.OrdinalIgnoreCase)) v = v[5..];
        var uri = UriConnRegex().Match(v);
        if (uri.Success)
        {
            var scheme = uri.Groups["scheme"].Value.ToLowerInvariant();
            var provider = scheme switch
            {
                "postgres" or "postgresql" => "PostgreSQL", "mysql" or "mariadb" => "MySQL", "mongodb" or "mongodb+srv" => "MongoDB", "redis" or "rediss" => "Redis",
                "sqlserver" => "SQL Server", "amqp" or "amqps" => "RabbitMQ", "kafka" => "Kafka", "oracle" => "Oracle", "cockroachdb" => "CockroachDB", _ => scheme,
            };
            var host = uri.Groups["host"].Value.ToLowerInvariant();
            var db = uri.Groups["db"].Success ? uri.Groups["db"].Value : null;
            if (db != null && (db.Contains('{') || db.Contains('$'))) db = null;
            return (string.IsNullOrEmpty(db) ? host : db, provider, host);
        }
        if (!v.Contains('=') || !v.Contains(';') && !Regex.IsMatch(v, @"(?i)^(host|server|data source)=")) return null;
        var parts = v.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0].Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First()[1].Trim());
        string? Get(params string[] keys) => keys.Select(k => parts.GetValueOrDefault(k)).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        var hostValue = Get("host", "server", "data source", "address", "addr", "network address", "accountendpoint");
        var dbName = Get("database", "initial catalog", "database name", "dbname");
        if (hostValue is null && dbName is null) return null;
        string prov;
        if (parts.ContainsKey("accountendpoint")) prov = "Cosmos DB";
        else if (parts.ContainsKey("host")) prov = "PostgreSQL";
        else if (hostValue != null && Regex.IsMatch(hostValue, @"\.(db|sqlite|sqlite3)$", RegexOptions.IgnoreCase)) prov = "SQLite";
        else if (parts.ContainsKey("initial catalog") || parts.ContainsKey("trusted_connection") || parts.ContainsKey("integrated security") || hostValue?.Contains("database.windows.net") == true) prov = "SQL Server";
        else if (Get("port") == "3306" || parts.ContainsKey("sslmode") && parts.ContainsKey("uid")) prov = "MySQL";
        else prov = "SQL Server";
        var h = hostValue?.Split(',')[0].Replace("tcp:", "").Trim().ToLowerInvariant();
        if (h != null && h.Contains(':') && prov != "Cosmos DB") h = h.Split(':')[0];
        if (prov == "Cosmos DB" && hostValue != null) h = HostOf(hostValue);
        if (prov == "SQLite") return (FileStem(hostValue!.Replace('\\', '/')), prov, null);
        return (dbName ?? h ?? "database", prov, h);
    }

    /// <summary>Adds Database / infrastructure facts for a connection string value.</summary>
    public static bool AddConnectionFacts(AnalysisResult result, string key, string value, int line)
    {
        if (ParseConnectionString(value) is not { } db) return false;
        var evidence = $"{key} ({db.Provider})";
        if (db.Provider is "RabbitMQ" or "Kafka")
        {
            result.Facts.Add(Infra(db.Provider.ToLowerInvariant(), line, evidence, GraphEdgeKind.DependsOn));
            AddUnique(result.ProfileHints.Frameworks, db.Provider);
            return true;
        }
        var meta = new Dictionary<string, string> { ["provider"] = db.Provider };
        if (db.Host != null) meta["host"] = db.Host;
        result.Facts.Add(Database(db.Name, line, evidence, meta));
        AddUnique(result.ProfileHints.Databases, db.Provider);
        if (db.Host != null && ClassifyHost(db.Host) == HostClass.External) AddUnique(result.ProfileHints.ExternalIntegrations, db.Host);
        return true;
    }

    public static readonly (string Package, string Framework)[] NpmFrameworks =
    [
        ("react", "React"), ("next", "Next.js"), ("@angular/core", "Angular"), ("vue", "Vue"), ("svelte", "Svelte"), ("@sveltejs/kit", "SvelteKit"),
        ("express", "Express"), ("fastify", "Fastify"), ("@nestjs/core", "NestJS"), ("koa", "Koa"), ("hono", "Hono"), ("vite", "Vite"),
        ("typescript", "TypeScript"), ("kafkajs", "Kafka"), ("amqplib", "RabbitMQ"), ("@prisma/client", "Prisma"), ("typeorm", "TypeORM"),
        ("sequelize", "Sequelize"), ("mongoose", "MongoDB"), ("graphql", "GraphQL"), ("electron", "Electron"), ("react-native", "React Native"),
        ("nuxt", "Nuxt"), ("@remix-run/node", "Remix"), ("jest", "Jest"), ("vitest", "Vitest"), ("tailwindcss", "Tailwind CSS"), ("socket.io", "Socket.IO"),
    ];

    public static readonly (string Package, string Framework)[] PypiFrameworks =
    [
        ("fastapi", "FastAPI"), ("flask", "Flask"), ("django", "Django"), ("sqlalchemy", "SQLAlchemy"), ("pydantic", "Pydantic"), ("celery", "Celery"),
        ("kafka-python", "Kafka"), ("aiokafka", "Kafka"), ("confluent-kafka", "Kafka"), ("pika", "RabbitMQ"), ("uvicorn", "Uvicorn"), ("gunicorn", "Gunicorn"),
        ("psycopg2", "PostgreSQL"), ("psycopg2-binary", "PostgreSQL"), ("psycopg", "PostgreSQL"), ("asyncpg", "PostgreSQL"), ("pymongo", "MongoDB"),
        ("redis", "Redis"), ("pytest", "pytest"), ("alembic", "Alembic"), ("streamlit", "Streamlit"), ("torch", "PyTorch"), ("tensorflow", "TensorFlow"),
    ];

    [GeneratedRegex(@"^(?<scheme>postgres(?:ql)?|mysql|mariadb|mongodb(?:\+srv)?|rediss?|sqlserver|amqps?|kafka|oracle|cockroachdb)://(?:[^@/\s]*@)?(?<host>[^:/?,\s]+)(?::\d+)?(?:,[^/]*)?(?:/(?<db>[^?\s/;]+))?", RegexOptions.IgnoreCase)]
    private static partial Regex UriConnRegex();
}

// ====================================================================== npm

/// <summary>package.json: npm dependencies (DependsOn package nodes), the package name it provides, frameworks and entry scripts.</summary>
public sealed partial class PackageJsonAnalyzer : ILanguageAnalyzer
{
    public string Name => "package-json";
    public bool CanAnalyze(SourceDocument document) => FileName(document.Path) == "package.json";

    /// <summary>
    /// A package.json inside served static assets or a copied-in library folder (for example
    /// <c>wwwroot/lib/signalr/package.json</c>) describes someone else's package, not this repository's: treating
    /// it as "provides @microsoft/signalr" would link every consumer of that public package to this repository.
    /// </summary>
    public static bool IsVendoredCopy(string path) => VendoredPathRegex().IsMatch(path.Replace('\\', '/'));

    [GeneratedRegex(@"(?i)(^|/)(wwwroot|public|static|assets|bower_components|third[-_]?party|vendors?|external)/")]
    private static partial Regex VendoredPathRegex();

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        if (IsVendoredCopy(document.Path)) return result;
        using var json = ManifestKit.TryParseJson(document.Content);
        if (json is null || json.RootElement.ValueKind != JsonValueKind.Object) return result;
        var root = json.RootElement;
        var text = document.Content;
        var meta = new Dictionary<string, string>();
        var hints = result.ProfileHints;

        var isPrivate = root.TryGetProperty("private", out var priv) && priv.ValueKind == JsonValueKind.True;
        if (root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
        {
            meta["package"] = name.GetString()!;
            if (!isPrivate || root.TryGetProperty("publishConfig", out _)) AddUnique(hints.ProvidesPackages, $"npm:{name.GetString()}");
        }
        if (root.TryGetProperty("version", out var ver) && ver.ValueKind == JsonValueKind.String) meta["version"] = ver.GetString()!;

        foreach (var (section, scope, conf) in new[] { ("dependencies", "prod", 1.0), ("peerDependencies", "peer", 0.8), ("devDependencies", "dev", 0.6), ("optionalDependencies", "optional", 0.7) })
        {
            if (!root.TryGetProperty(section, out var deps) || deps.ValueKind != JsonValueKind.Object) continue;
            foreach (var dep in deps.EnumerateObject())
            {
                var version = dep.Value.ValueKind == JsonValueKind.String ? dep.Value.GetString() : null;
                var line = ManifestKit.LineOf(text, $"\"{dep.Name}\"");
                var fact = Package("npm", dep.Name, version, line, $"{section}: {dep.Name}@{version}");
                fact.TargetMetadata!["scope"] = scope;
                result.Facts.Add(fact with { Confidence = conf });
                if (scope is "prod" or "peer") AddUnique(hints.Packages, $"npm:{dep.Name}");
                foreach (var (pkg, fw) in ManifestKit.NpmFrameworks)
                    if (dep.Name == pkg && scope != "dev" || dep.Name == pkg && fw is "TypeScript" or "Vite" or "Jest" or "Vitest") AddUnique(hints.Frameworks, fw);
            }
        }

        if (root.TryGetProperty("main", out var main) && main.ValueKind == JsonValueKind.String) AddUnique(hints.EntryPoints, $"{document.Path}: main {main.GetString()}");
        if (root.TryGetProperty("bin", out var bin)) AddUnique(hints.EntryPoints, $"{document.Path}: bin");
        if (root.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object)
        {
            var list = new List<string>();
            foreach (var s in scripts.EnumerateObject())
            {
                list.Add(s.Name);
                if (s.Name is "start" or "serve" or "dev" && s.Value.ValueKind == JsonValueKind.String)
                    AddUnique(hints.EntryPoints, $"npm run {s.Name}: {Truncate(s.Value.GetString(), 120)}");
            }
            meta["scripts"] = Truncate(string.Join(",", list), 500);
        }
        if (root.TryGetProperty("workspaces", out _)) meta["monorepo"] = "true";
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, "npm", meta, meta.TryGetValue("package", out var pn) ? $"npm package {pn}" : null));
        return result;
    }
}

// ====================================================================== .NET

/// <summary>*.csproj / Directory.Packages.props / packages.config: NuGet references, project SDK (web/worker), target framework, provided package id.</summary>
public sealed class DotNetProjectAnalyzer : ILanguageAnalyzer
{
    public string Name => "dotnet-project";

    public bool CanAnalyze(SourceDocument document)
    {
        var f = FileName(document.Path).ToLowerInvariant();
        return f.EndsWith(".csproj") || f.EndsWith(".fsproj") || f.EndsWith(".vbproj") || f is "directory.packages.props" or "directory.build.props" or "packages.config";
    }

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var xml = ManifestKit.TryParseXml(document.Content);
        if (xml?.Root is null) return result;
        var root = xml.Root;
        var file = FileName(document.Path);
        var hints = result.ProfileHints;
        var meta = new Dictionary<string, string>();

        if (file.Equals("packages.config", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var p in root.Elements().Where(e => ManifestKit.ElementName(e) == "package"))
            {
                var id = p.Attribute("id")?.Value;
                if (id is null) continue;
                result.Facts.Add(Package("nuget", id, p.Attribute("version")?.Value, ManifestKit.XmlLine(p), $"packages.config: {id}"));
                AddUnique(hints.Packages, $"nuget:{id}");
            }
            result.Symbols.Add(ManifestKit.ConfigSymbol(document, "nuget"));
            return result;
        }

        var sdk = root.Attribute("Sdk")?.Value ?? root.Elements().FirstOrDefault(e => ManifestKit.ElementName(e) == "Sdk")?.Attribute("Name")?.Value;
        if (sdk != null)
        {
            meta["sdk"] = sdk;
            if (sdk.Contains("Web", StringComparison.OrdinalIgnoreCase)) AddUnique(hints.Frameworks, "ASP.NET Core");
            if (sdk.Contains("Worker", StringComparison.OrdinalIgnoreCase)) AddUnique(hints.Frameworks, "Worker Service");
            if (sdk.Contains("BlazorWebAssembly", StringComparison.OrdinalIgnoreCase)) AddUnique(hints.Frameworks, "Blazor WebAssembly");
            if (sdk.Contains("Razor", StringComparison.OrdinalIgnoreCase)) AddUnique(hints.Frameworks, "Razor");
            if (sdk.Contains("Aspire", StringComparison.OrdinalIgnoreCase)) AddUnique(hints.Frameworks, ".NET Aspire");
        }

        string? Prop(string name) => root.Descendants().FirstOrDefault(e => ManifestKit.ElementName(e) == name && e.Parent != null && ManifestKit.ElementName(e.Parent) == "PropertyGroup")?.Value.Trim();
        var tfm = Prop("TargetFramework") ?? Prop("TargetFrameworks");
        if (tfm != null)
        {
            meta["targetFramework"] = tfm;
            foreach (var t in tfm.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var m = Regex.Match(t, @"^net(\d+)\.(\d+)");
                if (m.Success && int.Parse(m.Groups[1].Value) >= 5) AddUnique(hints.Frameworks, $".NET {m.Groups[1].Value}");
            }
        }
        var outputType = Prop("OutputType");
        if (outputType != null) meta["outputType"] = outputType;
        if (outputType?.Equals("Exe", StringComparison.OrdinalIgnoreCase) == true || sdk?.Contains("Web", StringComparison.OrdinalIgnoreCase) == true)
            AddUnique(hints.EntryPoints, document.Path);

        var isTest = Regex.IsMatch(file, @"\.Tests?\.|Tests?\.csproj$|\.Specs?\.", RegexOptions.IgnoreCase)
                     || root.Descendants().Any(e => ManifestKit.ElementName(e) == "PackageReference" && (e.Attribute("Include")?.Value ?? "") is "Microsoft.NET.Test.Sdk");
        var packable = Prop("IsPackable");
        if (file.EndsWith("proj", StringComparison.OrdinalIgnoreCase) && !isTest && !string.Equals(packable, "false", StringComparison.OrdinalIgnoreCase))
        {
            var packageId = Prop("PackageId") ?? Prop("AssemblyName") ?? Regex.Replace(FileName(document.Path), @"\.(cs|fs|vb)proj$", "", RegexOptions.IgnoreCase);
            if (!packageId.Contains("$(")) { AddUnique(hints.ProvidesPackages, $"nuget:{packageId}"); meta["packageId"] = packageId; }
        }
        if (isTest) meta["test"] = "true";

        var centralVersions = 0;
        foreach (var e in root.Descendants())
        {
            var en = ManifestKit.ElementName(e);
            if (en is "PackageReference" or "GlobalPackageReference")
            {
                var id = e.Attribute("Include")?.Value ?? e.Attribute("Update")?.Value;
                if (string.IsNullOrWhiteSpace(id)) continue;
                var version = e.Attribute("Version")?.Value ?? e.Attribute("VersionOverride")?.Value ?? ManifestKit.Child(e, "Version");
                var fact = Package("nuget", id, version, ManifestKit.XmlLine(e), $"PackageReference {id} {version}".Trim());
                result.Facts.Add(isTest ? fact with { Confidence = 0.6 } : fact);
                if (!isTest) AddUnique(hints.Packages, $"nuget:{id}");
                FrameworkFromNuget(hints, id);
            }
            else if (en == "PackageVersion") centralVersions++;
            else if (en == "ProjectReference" && e.Attribute("Include")?.Value is { } pr)
            {
                var refName = Regex.Replace(pr.Replace('\\', '/').Split('/').Last(), @"\.(cs|fs|vb)proj$", "", RegexOptions.IgnoreCase);
                meta["projectReferences"] = meta.TryGetValue("projectReferences", out var existing) ? existing + "," + refName : refName;
                // a reference that leaves the repository (../../other-repo/...) is a real cross-repo dependency
                if (pr.Replace('\\', '/').Split('/').Count(s => s == "..") > document.Path.Count(c => c == '/'))
                    result.Facts.Add(Package("nuget", refName, null, ManifestKit.XmlLine(e), $"ProjectReference {pr}"));
            }
        }
        if (centralVersions > 0) meta["centralPackageVersions"] = centralVersions.ToString();
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, "msbuild", meta, sdk is null ? null : $"{FileName(document.Path)} (Sdk={sdk}{(tfm is null ? "" : ", " + tfm)})"));
        return result;
    }

    private static void FrameworkFromNuget(RepositoryProfile hints, string id)
    {
        var map = new (string Prefix, string Framework)[]
        {
            ("Microsoft.EntityFrameworkCore", "EF Core"), ("MassTransit", "MassTransit"), ("MediatR", "MediatR"), ("Dapper", "Dapper"), ("Refit", "Refit"),
            ("Npgsql", "PostgreSQL"), ("Microsoft.Data.SqlClient", "SQL Server"), ("Confluent.Kafka", "Kafka"), ("RabbitMQ.Client", "RabbitMQ"),
            ("Azure.Messaging.ServiceBus", "Azure Service Bus"), ("StackExchange.Redis", "Redis"), ("MongoDB.Driver", "MongoDB"), ("Grpc.AspNetCore", "gRPC"),
            ("Serilog", "Serilog"), ("Hangfire", "Hangfire"), ("Swashbuckle", "Swagger"), ("Microsoft.AspNetCore.OpenApi", "OpenAPI"), ("Polly", "Polly"),
            ("NServiceBus", "NServiceBus"), ("Wolverine", "Wolverine"), ("Dapr", "Dapr"), ("OpenTelemetry", "OpenTelemetry"), ("FluentValidation", "FluentValidation"),
        };
        foreach (var (prefix, fw) in map)
            if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) AddUnique(hints.Frameworks, fw);
        if (id.StartsWith("Microsoft.EntityFrameworkCore.SqlServer", StringComparison.OrdinalIgnoreCase)) AddUnique(hints.Databases, "SQL Server");
        if (id.StartsWith("Npgsql.EntityFrameworkCore", StringComparison.OrdinalIgnoreCase) || id.Equals("Npgsql", StringComparison.OrdinalIgnoreCase)) AddUnique(hints.Databases, "PostgreSQL");
        if (id.StartsWith("MongoDB.Driver", StringComparison.OrdinalIgnoreCase)) AddUnique(hints.Databases, "MongoDB");
        if (id.StartsWith("StackExchange.Redis", StringComparison.OrdinalIgnoreCase)) AddUnique(hints.Databases, "Redis");
    }
}

// ====================================================================== Python

/// <summary>requirements*.txt, pyproject.toml (PEP 621 + Poetry), Pipfile.</summary>
public sealed partial class PythonManifestAnalyzer : ILanguageAnalyzer
{
    public string Name => "python-manifest";

    public bool CanAnalyze(SourceDocument document)
    {
        var f = FileName(document.Path).ToLowerInvariant();
        return f is "pyproject.toml" or "pipfile" or "setup.cfg" || Regex.IsMatch(f, @"^requirements.*\.(txt|in)$");
    }

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var f = FileName(document.Path).ToLowerInvariant();
        var text = document.Content;
        var lines = text.Split('\n');
        var meta = new Dictionary<string, string>();
        void AddDep(string name, string? version, int line, double conf = 1.0)
        {
            name = name.Trim().Trim('"', '\'');
            if (name.Length == 0 || name.Equals("python", StringComparison.OrdinalIgnoreCase)) return;
            result.Facts.Add(Package("pypi", name, version, line, $"{FileName(document.Path)}: {name} {version}".Trim()) with { Confidence = conf });
            if (conf >= 0.9) AddUnique(result.ProfileHints.Packages, $"pypi:{name.ToLowerInvariant()}");
            foreach (var (pkg, fw) in ManifestKit.PypiFrameworks)
                if (name.Equals(pkg, StringComparison.OrdinalIgnoreCase)) AddUnique(result.ProfileHints.Frameworks, fw);
        }

        if (f.StartsWith("requirements"))
        {
            var dev = f.Contains("dev") || f.Contains("test");
            for (var i = 0; i < lines.Length; i++)
            {
                var m = RequirementRegex().Match(lines[i]);
                if (m.Success) AddDep(m.Groups["name"].Value, m.Groups["ver"].Success ? m.Groups["ver"].Value.Trim() : null, i + 1, dev ? 0.6 : 1.0);
            }
            result.Symbols.Add(ManifestKit.ConfigSymbol(document, "pip"));
            return result;
        }

        // TOML-ish: track [table] headers, key = value, multi-line arrays
        var table = "";
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith('#') || line.Length == 0) continue;
            var header = Regex.Match(line, @"^\[\[?([^\]]+)\]\]?$");
            if (header.Success) { table = header.Groups[1].Value.Trim().ToLowerInvariant(); continue; }
            var kv = Regex.Match(line, @"^([\w.\-""']+)\s*=\s*(.*)$");
            if (!kv.Success) continue;
            var key = kv.Groups[1].Value.Trim('"', '\'');
            var value = kv.Groups[2].Value.Trim();
            if (value.StartsWith('[') && !value.Contains(']'))
            {
                var j = i + 1;
                while (j < lines.Length && !lines[j].Contains(']')) value += " " + lines[j++].Trim();
                if (j < lines.Length) value += " " + lines[j].Trim();
                i = j;
            }
            var startLine = i + 1;
            if ((table is "project" or "tool.poetry") && key == "name")
            {
                var pkg = value.Trim('"', '\'');
                meta["package"] = pkg;
                AddUnique(result.ProfileHints.ProvidesPackages, $"pypi:{pkg.ToLowerInvariant()}");
            }
            else if (table == "project" && key is "dependencies")
                foreach (Match d in Regex.Matches(value, @"[""']([^""']+)[""']"))
                {
                    var rm = RequirementRegex().Match(d.Groups[1].Value);
                    if (rm.Success) AddDep(rm.Groups["name"].Value, rm.Groups["ver"].Success ? rm.Groups["ver"].Value : null, startLine);
                }
            else if (table.StartsWith("project.optional-dependencies") || table == "project" && key == "optional-dependencies")
                foreach (Match d in Regex.Matches(value, @"[""']([^""']+)[""']"))
                {
                    var rm = RequirementRegex().Match(d.Groups[1].Value);
                    if (rm.Success) AddDep(rm.Groups["name"].Value, null, startLine, 0.6);
                }
            else if (table is "tool.poetry.dependencies" or "packages")
                AddDep(key, value.Trim('"', '\''), startLine);
            else if (table.StartsWith("tool.poetry.group") || table is "tool.poetry.dev-dependencies" or "dev-packages")
                AddDep(key, value.Trim('"', '\''), startLine, 0.6);
            else if (table == "project.scripts" || table == "tool.poetry.scripts")
                AddUnique(result.ProfileHints.EntryPoints, $"{key} = {value.Trim('"', '\'')}");
        }
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, f == "pipfile" ? "pipenv" : "pyproject", meta));
        return result;
    }

    [GeneratedRegex(@"^\s*(?<name>[A-Za-z0-9][A-Za-z0-9._\-]*)(?:\[[^\]]*\])?\s*(?<ver>(?:[=<>!~]=?|===)\s*[^;#\s,]+(?:\s*,\s*[=<>!~]=?\s*[^;#\s,]+)*)?")]
    private static partial Regex RequirementRegex();
}

// ====================================================================== Go modules

public sealed partial class GoModAnalyzer : ILanguageAnalyzer
{
    public string Name => "go-mod";
    public bool CanAnalyze(SourceDocument document) => FileName(document.Path) == "go.mod";

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var lines = document.Content.Split('\n');
        var meta = new Dictionary<string, string>();
        var inRequire = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("module ", StringComparison.Ordinal))
            {
                var module = line[7..].Trim().Trim('"');
                meta["module"] = module;
                AddUnique(result.ProfileHints.ProvidesPackages, $"go:{module}");
                continue;
            }
            if (line.StartsWith("go ", StringComparison.Ordinal)) { meta["go"] = line[3..].Trim(); AddUnique(result.ProfileHints.Frameworks, $"Go {line[3..].Trim()}"); continue; }
            if (line.StartsWith("require (", StringComparison.Ordinal)) { inRequire = true; continue; }
            if (inRequire && line.StartsWith(')')) { inRequire = false; continue; }
            var req = inRequire ? line : line.StartsWith("require ", StringComparison.Ordinal) ? line[8..].Trim() : null;
            if (req is null) continue;
            var m = ReqRegex().Match(req);
            if (!m.Success) continue;
            var indirect = req.Contains("// indirect", StringComparison.Ordinal);
            var path = m.Groups[1].Value;
            result.Facts.Add(Package("go", path, m.Groups[2].Value, i + 1, $"require {path} {m.Groups[2].Value}") with { Confidence = indirect ? 0.5 : 1.0 });
            if (!indirect) AddUnique(result.ProfileHints.Packages, $"go:{path}");
        }
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, "go-module", meta, meta.TryGetValue("module", out var mod) ? $"module {mod}" : null));
        return result;
    }

    [GeneratedRegex(@"^([^\s]+)\s+(v[^\s]+)")]
    private static partial Regex ReqRegex();
}

// ====================================================================== Maven / Gradle

public sealed partial class JvmBuildAnalyzer : ILanguageAnalyzer
{
    public string Name => "jvm-build";

    public bool CanAnalyze(SourceDocument document)
    {
        var f = FileName(document.Path);
        return f is "pom.xml" or "build.gradle" or "build.gradle.kts" or "settings.gradle" or "settings.gradle.kts";
    }

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var meta = new Dictionary<string, string>();
        var hints = result.ProfileHints;
        if (FileName(document.Path) == "pom.xml")
        {
            var xml = ManifestKit.TryParseXml(document.Content);
            if (xml?.Root is null) return result;
            var root = xml.Root;
            var parentEl = root.Elements().FirstOrDefault(e => ManifestKit.ElementName(e) == "parent");
            var group = ManifestKit.Child(root, "groupId") ?? (parentEl is null ? null : ManifestKit.Child(parentEl, "groupId"));
            var artifact = ManifestKit.Child(root, "artifactId");
            if (artifact != null)
            {
                var id = group is null ? artifact : $"{group}:{artifact}";
                meta["artifact"] = id;
                AddUnique(hints.ProvidesPackages, $"maven:{id}");
            }
            if (parentEl != null && (ManifestKit.Child(parentEl, "artifactId") ?? "").Contains("spring-boot")) AddUnique(hints.Frameworks, "Spring Boot");
            foreach (var dep in root.Descendants().Where(e => ManifestKit.ElementName(e) == "dependency"))
            {
                var g = ManifestKit.Child(dep, "groupId");
                var a = ManifestKit.Child(dep, "artifactId");
                if (a is null) continue;
                var scope = ManifestKit.Child(dep, "scope");
                var name = g is null ? a : $"{g}:{a}";
                result.Facts.Add(Package("maven", name, ManifestKit.Child(dep, "version"), ManifestKit.XmlLine(dep), $"<dependency> {name}") with { Confidence = scope == "test" ? 0.6 : 1.0 });
                if (scope != "test") AddUnique(hints.Packages, $"maven:{name}");
                Framework(hints, name);
            }
            result.Symbols.Add(ManifestKit.ConfigSymbol(document, "maven", meta));
            return result;
        }

        var text = document.Content;
        var lex = Lexer.Lex(text, LexStyle.Jvm);
        var lines = new LineMap(text);
        foreach (Match m in GradleDepRegex().Matches(lex.Code))
        {
            var s = lex.StringAt(m.Index + m.Length);
            if (s is null) continue;
            var parts = s.Value.Split(':');
            if (parts.Length < 2) continue;
            var name = $"{parts[0]}:{parts[1]}";
            var conf = m.Groups["cfg"].Value.StartsWith("test", StringComparison.OrdinalIgnoreCase) ? 0.6 : 1.0;
            result.Facts.Add(Package("maven", name, parts.Length > 2 ? parts[2] : null, lines.LineOf(m.Index), $"{m.Groups["cfg"].Value} {s.Value}") with { Confidence = conf });
            if (conf >= 1.0) AddUnique(hints.Packages, $"maven:{name}");
            Framework(hints, name);
        }
        if (text.Contains("org.springframework.boot", StringComparison.Ordinal)) AddUnique(hints.Frameworks, "Spring Boot");
        if (text.Contains("kotlin(\"jvm\")", StringComparison.Ordinal) || text.Contains("org.jetbrains.kotlin", StringComparison.Ordinal)) AddUnique(hints.Frameworks, "Kotlin");
        if (text.Contains("io.ktor", StringComparison.Ordinal)) AddUnique(hints.Frameworks, "Ktor");
        var rootName = Regex.Match(text, @"rootProject\.name\s*=\s*['""]([^'""]+)['""]");
        if (rootName.Success) meta["project"] = rootName.Groups[1].Value;
        var groupM = Regex.Match(text, @"(?m)^\s*group\s*=\s*['""]([^'""]+)['""]");
        if (groupM.Success) meta["group"] = groupM.Groups[1].Value;
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, "gradle", meta));
        return result;
    }

    private static void Framework(RepositoryProfile hints, string name)
    {
        if (name.StartsWith("org.springframework.boot", StringComparison.Ordinal)) AddUnique(hints.Frameworks, "Spring Boot");
        if (name.Contains("spring-kafka") || name.StartsWith("org.apache.kafka", StringComparison.Ordinal)) AddUnique(hints.Frameworks, "Kafka");
        if (name.Contains("spring-boot-starter-amqp")) AddUnique(hints.Frameworks, "RabbitMQ");
        if (name.Contains("postgresql")) AddUnique(hints.Databases, "PostgreSQL");
        if (name.Contains("mysql")) AddUnique(hints.Databases, "MySQL");
        if (name.Contains("mssql")) AddUnique(hints.Databases, "SQL Server");
        if (name.Contains("spring-boot-starter-data-jpa")) AddUnique(hints.Frameworks, "Spring Data JPA");
        if (name.Contains("spring-cloud-starter-openfeign")) AddUnique(hints.Frameworks, "OpenFeign");
    }

    [GeneratedRegex(@"\b(?<cfg>implementation|api|compile|compileOnly|runtimeOnly|testImplementation|testRuntimeOnly|kapt|ksp|annotationProcessor)\s*\(?\s*(?=['""])")]
    private static partial Regex GradleDepRegex();
}

// ====================================================================== Dockerfile

/// <summary>Dockerfile: base images (DependsOn infra image nodes), exposed ports and the container entry point.</summary>
public sealed partial class DockerfileAnalyzer : ILanguageAnalyzer
{
    public string Name => "dockerfile";
    public bool CanAnalyze(SourceDocument document) => document.Language == "dockerfile";

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var text = Regex.Replace(document.Content, @"\\\r?\n", " "); // join continuation lines (line numbers approximate for multi-line instructions)
        var lines = document.Content.Split('\n');
        var images = new List<string>();
        var stages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ports = new List<string>();
        string? entry = null, cmd = null;
        foreach (Match m in InstructionRegex().Matches(text))
        {
            var instr = m.Groups["i"].Value.ToUpperInvariant();
            var args = m.Groups["a"].Value.Trim();
            var line = ManifestKit.LineOf(document.Content, m.Value.Trim().Split(' ')[0] + " " + args.Split(' ')[0]);
            switch (instr)
            {
                case "FROM":
                {
                    var fm = Regex.Match(args, @"^(?:--platform=\S+\s+)?(\S+)(?:\s+AS\s+(\S+))?", RegexOptions.IgnoreCase);
                    var image = fm.Groups[1].Value;
                    if (fm.Groups[2].Success) stages.Add(fm.Groups[2].Value);
                    if (stages.Contains(image) || image.Equals("scratch", StringComparison.OrdinalIgnoreCase)) break;
                    images.Add(image);
                    var bare = Regex.Replace(image, @"[:@].*$", "");
                    result.Facts.Add(Infra("image:" + bare, line, $"FROM {image}", GraphEdgeKind.DependsOn, new() { ["image"] = image }, 0.8));
                    ImageFramework(result.ProfileHints, bare);
                    break;
                }
                case "EXPOSE":
                    ports.AddRange(args.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                    break;
                case "ENTRYPOINT": entry = args; break;
                case "CMD": cmd = args; break;
                case "ENV" or "ARG":
                    foreach (Match url in Regex.Matches(args, @"https?://[^\s""']+"))
                        AddUrlFacts(result, url.Value, line, $"{instr} {Truncate(args, 160)}", asEndpoint: false);
                    break;
            }
        }
        var start = entry ?? cmd;
        if (start != null) AddUnique(result.ProfileHints.EntryPoints, $"{document.Path}: {(entry != null ? "ENTRYPOINT" : "CMD")} {Truncate(start, 160)}");
        var meta = new Dictionary<string, string>();
        if (images.Count > 0) meta["baseImages"] = string.Join(",", images);
        if (images.Count > 0) meta["runtimeImage"] = images[^1];
        if (ports.Count > 0) meta["exposedPorts"] = string.Join(",", ports);
        if (start != null) meta["entrypoint"] = Truncate(start, 300);
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, "dockerfile", meta, images.Count > 0 ? $"Dockerfile FROM {images[^1]}" : null));
        return result;
    }

    private static void ImageFramework(RepositoryProfile hints, string image)
    {
        var i = image.ToLowerInvariant();
        if (i.Contains("dotnet/aspnet")) AddUnique(hints.Frameworks, "ASP.NET Core");
        else if (i.Contains("dotnet/runtime")) AddUnique(hints.Frameworks, ".NET");
        else if (i.EndsWith("/node") || i == "node") AddUnique(hints.Frameworks, "Node.js");
        else if (i.EndsWith("/python") || i == "python") AddUnique(hints.Frameworks, "Python");
        else if (i.EndsWith("golang") || i == "golang") AddUnique(hints.Frameworks, "Go");
        else if (i.Contains("nginx")) AddUnique(hints.Frameworks, "nginx");
        else if (i.Contains("temurin") || i.Contains("openjdk") || i.Contains("/java")) AddUnique(hints.Frameworks, "Java");
    }

    [GeneratedRegex(@"(?im)^\s*(?<i>FROM|EXPOSE|ENTRYPOINT|CMD|ENV|ARG)\s+(?<a>.+)$")]
    private static partial Regex InstructionRegex();
}
