using System.Text.Json;
using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;
using static ContextColony.Infrastructure.Indexing.Analysis.AnalysisKit;

namespace ContextColony.Infrastructure.Indexing.Analysis;

internal static class YamlJson
{
    /// <summary>Converts JSON to the same node model as YAML so OpenAPI/AsyncAPI analyzers handle both formats with one code path.</summary>
    public static YNode FromJson(JsonElement e, string text) => e.ValueKind switch
    {
        JsonValueKind.Object => new YNode { Line = 1, Map = e.EnumerateObject().Select(p => new KeyValuePair<string, YNode>(p.Name, WithLine(FromJson(p.Value, text), text, p.Name))).ToList() },
        JsonValueKind.Array => new YNode { Line = 1, Seq = e.EnumerateArray().Select(x => FromJson(x, text)).ToList() },
        JsonValueKind.String => new YNode { Line = 1, Scalar = e.GetString() },
        JsonValueKind.Null => new YNode { Line = 1 },
        _ => new YNode { Line = 1, Scalar = e.GetRawText() },
    };

    private static YNode WithLine(YNode n, string text, string key) =>
        new() { Line = ManifestKit.LineOf(text, $"\"{key}\""), Scalar = n.Scalar, Map = n.Map, Seq = n.Seq };

    public static YNode? Load(SourceDocument doc)
    {
        if (doc.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            using var json = ManifestKit.TryParseJson(doc.Content);
            return json is null ? null : FromJson(json.RootElement, doc.Content);
        }
        return MiniYaml.Parse(doc.Content);
    }
}

// ====================================================================== docker-compose

/// <summary>
/// docker-compose: the runtime topology. Services not built from this repository become Service nodes
/// (DeploysWith) — the cross-repo resolver later matches those names to other indexed repositories; well-known
/// images (postgres, rabbitmq, kafka…) become infrastructure/database nodes; environment URLs/connection strings
/// reveal who talks to whom.
/// </summary>
public sealed partial class DockerComposeAnalyzer : ILanguageAnalyzer
{
    public string Name => "docker-compose";
    public bool CanAnalyze(SourceDocument document) => ComposeRegex().IsMatch(FileName(document.Path));

    private static readonly (string Image, string Name, bool Database)[] KnownImages =
    [
        ("postgres", "PostgreSQL", true), ("pgvector", "PostgreSQL", true), ("postgis", "PostgreSQL", true), ("mysql", "MySQL", true), ("mariadb", "MariaDB", true),
        ("mcr.microsoft.com/mssql", "SQL Server", true), ("mcr.microsoft.com/azure-sql-edge", "SQL Server", true), ("mongo", "MongoDB", true), ("redis", "Redis", true),
        ("valkey", "Redis", true), ("elasticsearch", "Elasticsearch", true), ("opensearch", "OpenSearch", true), ("cassandra", "Cassandra", true), ("neo4j", "Neo4j", true),
        ("rabbitmq", "RabbitMQ", false), ("confluentinc/cp-kafka", "Kafka", false), ("bitnami/kafka", "Kafka", false), ("apache/kafka", "Kafka", false), ("redpanda", "Redpanda", false),
        ("nats", "NATS", false), ("zookeeper", "ZooKeeper", false), ("minio", "MinIO", false), ("azurite", "Azurite", false), ("localstack", "LocalStack", false),
        ("jaegertracing", "Jaeger", false), ("otel/opentelemetry-collector", "OpenTelemetry Collector", false), ("prom/prometheus", "Prometheus", false),
        ("grafana", "Grafana", false), ("nginx", "nginx", false), ("traefik", "Traefik", false), ("keycloak", "Keycloak", false), ("seq", "Seq", false),
        ("mailhog", "MailHog", false), ("ollama", "Ollama", false), ("consul", "Consul", false), ("vault", "Vault", false), ("memcached", "Memcached", true),
    ];

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var root = MiniYaml.Parse(document.Content);
        var services = root?["services"];
        if (services?.Map is null) { result.Symbols.Add(ManifestKit.ConfigSymbol(document, "docker-compose")); return result; }
        var names = new List<string>();
        foreach (var (name, svc) in services.Entries)
        {
            names.Add(name);
            var image = svc["image"]?.Scalar;
            var builtHere = svc["build"] != null;
            var line = svc.Line;
            var serviceKey = GraphKeys.Service(name);
            if (image != null && MatchKnown(image) is { } known)
            {
                var meta = new Dictionary<string, string> { ["image"] = image, ["composeService"] = name };
                if (known.Database)
                {
                    result.Facts.Add(Database(name, line, $"compose service {name}: {image}", new() { ["provider"] = known.Name, ["image"] = image }) with { Edge = GraphEdgeKind.DeploysWith });
                    AddUnique(result.ProfileHints.Databases, known.Name);
                }
                else
                {
                    result.Facts.Add(Infra(known.Name.ToLowerInvariant(), line, $"compose service {name}: {image}", GraphEdgeKind.DeploysWith, meta));
                    if (known.Name is "RabbitMQ" or "Kafka" or "NATS" or "Redpanda") AddUnique(result.ProfileHints.Frameworks, known.Name);
                }
            }
            else if (!builtHere)
            {
                result.Facts.Add(Service(name, line, $"compose service {name}{(image is null ? "" : ": " + image)}", GraphEdgeKind.DeploysWith, 0.8));
            }

            foreach (var dep in svc["depends_on"]?.Strings ?? [])
            {
                if (builtHere)
                    result.Facts.Add(Service(dep, svc["depends_on"]!.Line, $"{name} depends_on {dep}", GraphEdgeKind.DependsOn, 0.8));
                else
                    result.Facts.Add(new GraphFact(serviceKey, GraphNodeKind.Service, name, GraphEdgeKind.DependsOn, GraphKeys.Service(dep), GraphNodeKind.Service, dep.ToLowerInvariant(), 0.8,
                        svc["depends_on"]!.Line, $"{name} depends_on {dep}"));
            }

            // environment as map or list of KEY=VALUE
            var env = svc["environment"];
            var pairs = env?.Map?.Select(kv => (kv.Key, kv.Value.Scalar ?? "", kv.Value.Line))
                        ?? env?.Items.Where(i => i.Scalar != null && i.Scalar.Contains('=')).Select(i => SplitEnv(i.Scalar!, i.Line))
                        ?? [];
            foreach (var (key, value, envLine) in pairs)
            {
                if (!builtHere) continue; // only this repository's own services tell us what *it* talks to
                if (!ManifestKit.AddConnectionFacts(result, key, value, envLine) && value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    AddUrlFacts(result, value, envLine, $"{name}.environment.{key}", asEndpoint: true);
            }
            if (builtHere && svc["ports"] is { } ports)
                foreach (var p in ports.Strings) AddUnique(result.ProfileHints.EntryPoints, $"compose:{name} port {p}");
        }
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, "docker-compose", new() { ["services"] = Truncate(string.Join(",", names), 800) }, $"docker-compose services: {Truncate(string.Join(", ", names), 200)}"));
        return result;
    }

    private static (string Key, string Value, int Line) SplitEnv(string s, int line)
    {
        var eq = s.IndexOf('=');
        return (s[..eq], s[(eq + 1)..], line);
    }

    private static (string Name, bool Database)? MatchKnown(string image)
    {
        var bare = Regex.Replace(image.ToLowerInvariant(), @"[:@].*$", "");
        foreach (var (img, name, db) in KnownImages)
            if (bare == img || bare.EndsWith("/" + img) || bare.StartsWith(img + "/") || bare.StartsWith(img) && img.Contains('/')) return (name, db);
        return null;
    }

    [GeneratedRegex(@"^(docker-)?compose(\.[\w.-]+)?\.ya?ml$", RegexOptions.IgnoreCase)]
    private static partial Regex ComposeRegex();
}

// ====================================================================== application config

/// <summary>appsettings*.json, .env.example, application*.yml/properties, local.settings.json: connection strings and service URLs.</summary>
public sealed partial class AppConfigAnalyzer : ILanguageAnalyzer
{
    public string Name => "app-config";

    public bool CanAnalyze(SourceDocument document)
    {
        var f = FileName(document.Path).ToLowerInvariant();
        return Regex.IsMatch(f, @"^(appsettings(\.[\w-]+)?\.json|local\.settings\.json|\.env\.(example|sample|template|dist|defaults|development|local\.example)|env\.example|application(-[\w]+)?\.(ya?ml|properties)|bootstrap\.ya?ml|config\.(json|ya?ml)|settings(\.[\w-]+)?\.(json|ya?ml))$");
    }

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var f = FileName(document.Path).ToLowerInvariant();
        var leaves = new List<(string Key, string Value, int Line)>();
        if (f.EndsWith(".json"))
        {
            using var json = ManifestKit.TryParseJson(document.Content);
            if (json != null) WalkJson(json.RootElement, "", document.Content, leaves);
        }
        else if (f.EndsWith(".yml") || f.EndsWith(".yaml"))
        {
            foreach (var docNode in MiniYaml.ParseDocuments(document.Content)) WalkYaml(docNode, "", leaves);
        }
        else
        {
            var lines = document.Content.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var m = KeyValueRegex().Match(lines[i]);
                if (m.Success) leaves.Add((m.Groups[1].Value, m.Groups[2].Value.Trim().Trim('"', '\''), i + 1));
            }
        }

        var keys = new List<string>();
        foreach (var (key, value, line) in leaves)
        {
            keys.Add(key);
            if (string.IsNullOrWhiteSpace(value)) continue;
            var isConnKey = ConnKeyRegex().IsMatch(key);
            if ((isConnKey || value.Contains("://") || value.Contains(';')) && ManifestKit.AddConnectionFacts(result, key, value, line)) continue;
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                AddUrlFacts(result, value, line, $"{key} = {Truncate(value, 160)}", asEndpoint: true);
                continue;
            }
            if (TopicKeyRegex().IsMatch(key) && TopicValueRegex().IsMatch(value))
                result.Facts.Add(Topic(true, value, line, $"{key} = {value}", 0.5) with { Edge = GraphEdgeKind.References });
            if (Regex.IsMatch(key, @"(?i)bootstrap.?servers|kafka.*(broker|server)")) result.Facts.Add(Infra("kafka", line, $"{key} = {Truncate(value, 120)}", GraphEdgeKind.DependsOn));
            if (Regex.IsMatch(key, @"(?i)rabbit.*(host|uri|url)")) result.Facts.Add(Infra("rabbitmq", line, $"{key} = {Truncate(value, 120)}", GraphEdgeKind.DependsOn));
        }
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, "app-config", new() { ["keys"] = Truncate(string.Join(",", keys.Distinct()), 1500) }));
        return result;
    }

    private static void WalkJson(JsonElement e, string path, string text, List<(string, string, int)> leaves)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject()) WalkJson(p.Value, path.Length == 0 ? p.Name : $"{path}:{p.Name}", text, leaves);
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in e.EnumerateArray()) WalkJson(item, $"{path}:{i++}", text, leaves);
                break;
            case JsonValueKind.String:
                var last = path.Split(':').Last();
                leaves.Add((path, e.GetString() ?? "", ManifestKit.LineOf(text, $"\"{last}\"")));
                break;
        }
    }

    private static void WalkYaml(YNode n, string path, List<(string, string, int)> leaves)
    {
        if (n.Map != null) foreach (var (k, v) in n.Entries) WalkYaml(v, path.Length == 0 ? k : $"{path}.{k}", leaves);
        else if (n.Seq != null) { var i = 0; foreach (var item in n.Items) WalkYaml(item, $"{path}.{i++}", leaves); }
        else if (n.Scalar != null) leaves.Add((path, n.Scalar, n.Line));
    }

    [GeneratedRegex(@"^\s*(?:export\s+)?([A-Za-z_][\w.\-]*)\s*[=:]\s*(.*?)\s*$")]
    private static partial Regex KeyValueRegex();
    [GeneratedRegex(@"(?i)connectionstrings|connection|conn_?str|database_?url|db_?url|\bdsn\b|datasource\.url|mongo.*ur[il]|redis.*(url|connection)|_uri$|jdbc")]
    private static partial Regex ConnKeyRegex();
    [GeneratedRegex(@"(?i)(topic|queue|exchange|subject|channel)(_?name)?$")]
    private static partial Regex TopicKeyRegex();
    [GeneratedRegex(@"^[A-Za-z][\w.\-]{2,100}$")]
    private static partial Regex TopicValueRegex();
}

// ====================================================================== OpenAPI / Swagger

/// <summary>OpenAPI 3 / Swagger 2 documents (YAML or JSON): every operation becomes an Endpoint (with request/response schema names); schemas become MessageContract symbols.</summary>
public sealed partial class OpenApiAnalyzer : ILanguageAnalyzer
{
    public string Name => "openapi";
    private static readonly string[] Methods = ["get", "post", "put", "delete", "patch", "head", "options"];

    public bool CanAnalyze(SourceDocument document) =>
        document.Language is "json" or "yaml" && OpenApiMarkerRegex().IsMatch(document.Content.Length > 4000 ? document.Content[..4000] : document.Content);

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var root = YamlJson.Load(document);
        if (root?.Map is null) return result;
        var title = root["info"]?["title"]?.Scalar ?? FileStem(document.Path);
        var version = root["openapi"]?.Scalar ?? root["swagger"]?.Scalar ?? "";
        var basePath = root["basePath"]?.Scalar ?? "";
        var serverUrl = root["servers"]?.Items.FirstOrDefault()?["url"]?.Scalar;
        if (serverUrl != null && !serverUrl.Contains("://")) basePath = serverUrl;
        else if (serverUrl != null && GraphKeys.NormalizeRoute(serverUrl) is var sp && sp != "/") basePath = sp;
        if (basePath.Contains('{')) basePath = "";
        // a spec describing someone else's API (client folder) is consumed, not exposed
        var consumed = Regex.IsMatch(document.Path, @"(?i)(^|/)(clients?|external|third[-_]?party|vendor|upstream)/");
        var lines = new LineMap(document.Content);
        var count = 0;

        foreach (var (route, item) in root["paths"]?.Entries ?? [])
        foreach (var method in Methods)
        {
            var op = item[method];
            if (op is null) continue;
            var verb = method.ToUpperInvariant();
            var fullRoute = CombineRoute(basePath, route);
            var opId = op["operationId"]?.Scalar ?? $"{verb} {route}";
            var summary = op["summary"]?.Scalar ?? op["description"]?.Scalar;
            var request = RefName(op["requestBody"]?["content"]) ?? op["parameters"]?.Items.Where(p => p["in"]?.Scalar == "body").Select(p => RefName(p["schema"])).FirstOrDefault(x => x != null);
            var responses = op["responses"];
            var response = new[] { "200", "201", "202", "default" }.Select(code => responses?[code]).Where(r => r != null)
                .Select(r => RefName(r!["content"]) ?? RefName(r!["schema"])).FirstOrDefault(x => x != null);
            var line = op.Line > 0 ? op.Line : item.Line;
            var meta = new Dictionary<string, string>
            {
                ["method"] = verb, ["route"] = fullRoute, ["handler"] = opId, ["framework"] = "openapi", ["requestTypes"] = request ?? "", ["responseTypes"] = response ?? "",
                ["spec"] = title,
            };
            if (op["tags"] is { } tags) meta["tags"] = string.Join(",", tags.Strings);
            if (consumed)
            {
                result.Facts.Add(Consumes(verb, fullRoute, line, $"{title}: {opId}", new() { ["client"] = "openapi-spec" }, 0.7));
                continue;
            }
            var endLine = Math.Min(lines.LineCount, line + 40);
            result.Symbols.Add(new ExtractedSymbol(SymbolKind.Endpoint, $"{verb} {fullRoute}", $"{verb} {GraphKeys.NormalizeRoute(fullRoute)}", line, Math.Max(line, Math.Min(endLine, NextOpLine(item, method, line, endLine))),
                Cap(lines.Slice(document.Content, line, endLine)), $"{verb} {fullRoute} → {opId}", title, summary is null ? null : Truncate(summary, 1000), meta));
            result.Facts.Add(Exposes(verb, fullRoute, line, $"{title}: {opId}", new() { ["handler"] = opId }, 0.9));
            count++;
        }

        var schemas = root["components"]?["schemas"] ?? root["definitions"];
        foreach (var (name, schema) in (schemas?.Entries ?? []).Take(300))
        {
            var props = string.Join(",", (schema["properties"]?.Entries ?? []).Select(p => $"{p.Key}:{p.Value["type"]?.Scalar ?? RefName(p.Value) ?? "object"}"));
            result.Symbols.Add(new ExtractedSymbol(SymbolKind.MessageContract, name, $"{title}.{name}", schema.Line, schema.Line, $"{name}: {props}", $"schema {name}", title,
                schema["description"]?.Scalar, new() { ["properties"] = Truncate(props, 1500), ["dto"] = "true", ["spec"] = title }));
        }
        result.Facts.Add(Contract($"openapi:{title}", 1, $"OpenAPI {version} {title}", consumed ? GraphEdgeKind.References : GraphEdgeKind.Exposes));
        AddUnique(result.ProfileHints.Frameworks, "OpenAPI");
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, "openapi", new() { ["title"] = title, ["version"] = version, ["operations"] = count.ToString() }, $"OpenAPI {version}: {title}"));
        return result;
    }

    private static int NextOpLine(YNode item, string method, int line, int fallback)
    {
        var lines = item.Entries.Select(e => e.Value.Line).Where(l => l > line).ToList();
        return lines.Count == 0 ? fallback : lines.Min() - 1;
    }

    /// <summary>Schema name from a <c>$ref</c> (direct, array items, or under content/*/schema).</summary>
    private static string? RefName(YNode? n)
    {
        if (n is null) return null;
        if (n["$ref"]?.Scalar is { } r) return r.Split('/').Last();
        if (n["items"] is { } items && RefName(items) is { } ir) return ir + "[]";
        if (n["schema"] is { } schema) return RefName(schema);
        foreach (var (_, v) in n.Entries)
            if (v["schema"] is { } s && RefName(s) is { } name) return name;
        return null;
    }

    [GeneratedRegex(@"(?m)^\s*""?(openapi|swagger)""?\s*:\s*""?[23]")]
    private static partial Regex OpenApiMarkerRegex();
}

// ====================================================================== AsyncAPI

/// <summary>AsyncAPI 2/3 documents: channels become topics with the direction of this application's operations.</summary>
public sealed partial class AsyncApiAnalyzer : ILanguageAnalyzer
{
    public string Name => "asyncapi";

    public bool CanAnalyze(SourceDocument document) =>
        document.Language is "json" or "yaml" && MarkerRegex().IsMatch(document.Content.Length > 2000 ? document.Content[..2000] : document.Content);

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var root = YamlJson.Load(document);
        if (root?.Map is null) return result;
        var version = root["asyncapi"]?.Scalar ?? "";
        var title = root["info"]?["title"]?.Scalar ?? FileStem(document.Path);
        if (version.StartsWith('2'))
        {
            foreach (var (channel, item) in root["channels"]?.Entries ?? [])
            {
                // v2 semantics: "subscribe" = consumers may subscribe = this app PUBLISHES; "publish" = this app RECEIVES
                if (item["subscribe"] != null) result.Facts.Add(Topic(true, channel, item.Line, $"{title}: subscribe {channel}"));
                if (item["publish"] != null) result.Facts.Add(Topic(false, channel, item.Line, $"{title}: publish {channel}"));
            }
        }
        else
        {
            var channels = root["channels"]?.Entries.ToDictionary(e => e.Key, e => e.Value["address"]?.Scalar ?? e.Key) ?? [];
            foreach (var (opName, op) in root["operations"]?.Entries ?? [])
            {
                var action = op["action"]?.Scalar;
                var channelRef = op["channel"]?["$ref"]?.Scalar?.Split('/').Last();
                var address = channelRef != null && channels.TryGetValue(channelRef, out var a) ? a : channelRef ?? opName;
                if (action is "send" or "receive") result.Facts.Add(Topic(action == "send", address, op.Line, $"{title}: {action} {address} ({opName})"));
            }
        }
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, "asyncapi", new() { ["title"] = title, ["version"] = version }, $"AsyncAPI {version}: {title}"));
        return result;
    }

    [GeneratedRegex(@"(?m)^\s*""?asyncapi""?\s*:")]
    private static partial Regex MarkerRegex();
}

// ====================================================================== CI/CD

/// <summary>GitHub Actions, Azure Pipelines, GitLab CI, Bitbucket: triggers, jobs and deployment targets.</summary>
public sealed partial class CiPipelineAnalyzer : ILanguageAnalyzer
{
    public string Name => "ci-pipeline";

    public bool CanAnalyze(SourceDocument document) =>
        document.Language == "yaml" && Regex.IsMatch(document.Path, @"(?i)(^|/)\.github/workflows/[^/]+\.ya?ml$|(^|/)azure-pipelines[^/]*\.ya?ml$|(^|/)\.gitlab-ci\.ya?ml$|(^|/)bitbucket-pipelines\.ya?ml$|(^|/)\.azure-pipelines/[^/]+\.ya?ml$");

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var root = MiniYaml.Parse(document.Content);
        var meta = new Dictionary<string, string> { ["ci"] = document.Path.Contains(".github/") ? "github-actions" : document.Path.Contains("gitlab") ? "gitlab-ci" : document.Path.Contains("bitbucket") ? "bitbucket" : "azure-pipelines" };
        if (root?["name"]?.Scalar is { } name) meta["name"] = name;
        var on = root?["on"] ?? root?["true"] ?? root?["trigger"];
        if (on != null) meta["triggers"] = Truncate(string.Join(",", on.Map?.Select(e => e.Key) ?? on.Strings), 300);
        if (root?["jobs"] is { } jobs) meta["jobs"] = Truncate(string.Join(",", jobs.Entries.Select(e => e.Key)), 500);

        foreach (Match m in UsesRegex().Matches(document.Content))
        {
            var action = m.Groups[1].Value;
            var line = document.Content.AsSpan(0, m.Index).Count('\n') + 1;
            var a = action.ToLowerInvariant();
            if (a.Contains("deploy") || a.Contains("helm") || a.Contains("terraform") || a.Contains("cloudrun") || a.Contains("ecs") || a.Contains("aks") || a.Contains("webapp") || a.Contains("functions-action") || a.Contains("static-web-apps"))
                result.Facts.Add(Infra($"ci:{Regex.Replace(a, "@.*$", "")}", line, $"uses: {action}", GraphEdgeKind.DeploysWith, null, 0.7));
            if (a.StartsWith("docker/build-push-action")) AddUnique(result.ProfileHints.Frameworks, "Docker");
        }
        foreach (Match m in Regex.Matches(document.Content, @"(?:docker\s+push|image:\s*|tags:\s*)([\w.\-/]+\.(?:azurecr\.io|gcr\.io|ecr\.[\w.\-]+amazonaws\.com|ghcr\.io)[\w.\-/:${}]*)"))
            result.Facts.Add(Infra($"registry:{m.Groups[1].Value.Split('/')[0]}", document.Content.AsSpan(0, m.Index).Count('\n') + 1, Truncate(m.Value, 160), GraphEdgeKind.DeploysWith, null, 0.7));
        AddUnique(result.ProfileHints.ConfigFiles, document.Path);
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, "ci-pipeline", meta));
        return result;
    }

    [GeneratedRegex(@"(?m)^\s*-?\s*uses:\s*['""]?([\w.\-/]+@[\w.\-]+)")]
    private static partial Regex UsesRegex();
}

// ====================================================================== Kubernetes / Helm / Bicep / Terraform

/// <summary>Infrastructure-as-code: Kubernetes manifests, Helm charts, Bicep and Terraform resources become infrastructure nodes.</summary>
public sealed partial class InfrastructureAnalyzer : ILanguageAnalyzer
{
    public string Name => "infrastructure";

    public bool CanAnalyze(SourceDocument document)
    {
        if (document.Language is "hcl" or "bicep") return true;
        if (document.Language != "yaml") return false;
        if (FileName(document.Path) is "Chart.yaml") return true;
        var head = document.Content.Length > 3000 ? document.Content[..3000] : document.Content;
        return K8sMarkerRegex().IsMatch(head) && Regex.IsMatch(head, @"(?m)^kind:\s*\w+");
    }

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var meta = new Dictionary<string, string>();
        switch (document.Language)
        {
            case "bicep":
                AddUnique(result.ProfileHints.Frameworks, "Bicep");
                foreach (Match m in BicepResourceRegex().Matches(document.Content))
                {
                    var type = m.Groups["type"].Value;
                    var line = document.Content.AsSpan(0, m.Index).Count('\n') + 1;
                    result.Facts.Add(Infra($"azure:{type}/{m.Groups["sym"].Value}", line, Truncate(m.Value, 160), GraphEdgeKind.DeploysWith, new() { ["provider"] = "azure", ["type"] = type }));
                    InfraDb(result, type);
                }
                meta["iac"] = "bicep";
                break;
            case "hcl":
                AddUnique(result.ProfileHints.Frameworks, "Terraform");
                foreach (Match m in TerraformRegex().Matches(document.Content))
                {
                    var type = m.Groups["type"].Value;
                    var name = m.Groups["name"].Value;
                    var line = document.Content.AsSpan(0, m.Index).Count('\n') + 1;
                    if (m.Groups["kind"].Value == "module")
                        result.Facts.Add(Infra($"terraform-module:{type}", line, Truncate(m.Value, 160), GraphEdgeKind.DeploysWith));
                    else
                    {
                        result.Facts.Add(Infra($"tf:{type}.{name}", line, Truncate(m.Value, 160), GraphEdgeKind.DeploysWith, new() { ["provider"] = type.Split('_')[0], ["type"] = type }));
                        InfraDb(result, type);
                    }
                }
                meta["iac"] = "terraform";
                break;
            default:
                if (FileName(document.Path) == "Chart.yaml")
                {
                    var chart = MiniYaml.Parse(document.Content);
                    var name = chart?["name"]?.Scalar ?? FileStem(document.Path);
                    result.Facts.Add(Infra($"helm:{name}", 1, $"Helm chart {name}", GraphEdgeKind.DeploysWith));
                    foreach (var dep in chart?["dependencies"]?.Items ?? [])
                        if (dep["name"]?.Scalar is { } dn) result.Facts.Add(Infra($"helm:{dn}", dep.Line, $"chart dependency {dn}", GraphEdgeKind.DependsOn));
                    AddUnique(result.ProfileHints.Frameworks, "Helm");
                    meta["iac"] = "helm";
                    break;
                }
                AddUnique(result.ProfileHints.Frameworks, "Kubernetes");
                var kinds = new List<string>();
                foreach (var doc in MiniYaml.ParseDocuments(document.Content))
                {
                    var kind = doc["kind"]?.Scalar;
                    var name = doc["metadata"]?["name"]?.Scalar;
                    if (kind is null || name is null || name.Contains("{{")) continue;
                    kinds.Add($"{kind}/{name}");
                    result.Facts.Add(Infra($"k8s:{kind.ToLowerInvariant()}/{name}", doc.Line, $"{kind} {name}", GraphEdgeKind.DeploysWith, new() { ["kind"] = kind }));
                    var podSpec = doc["spec"]?["template"]?["spec"] ?? doc["spec"]?["jobTemplate"]?["spec"]?["template"]?["spec"];
                    foreach (var c in podSpec?["containers"]?.Items ?? [])
                    {
                        if (c["image"]?.Scalar is { } image && !image.Contains("{{"))
                            result.Facts.Add(Infra("image:" + Regex.Replace(image, @"[:@].*$", ""), c.Line, $"image: {image}", GraphEdgeKind.DependsOn, new() { ["image"] = image }, 0.8));
                        foreach (var env in c["env"]?.Items ?? [])
                        {
                            var key = env["name"]?.Scalar ?? "";
                            var value = env["value"]?.Scalar;
                            if (value is null) continue;
                            if (!ManifestKit.AddConnectionFacts(result, key, value, env.Line) && value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                                AddUrlFacts(result, value, env.Line, $"{name}.env.{key}", asEndpoint: true);
                        }
                    }
                    if (kind == "ConfigMap")
                        foreach (var (k, v) in doc["data"]?.Entries ?? [])
                            if (v.Scalar is { } value && value.StartsWith("http", StringComparison.OrdinalIgnoreCase)) AddUrlFacts(result, value, v.Line, $"{name}.{k}", true);
                    if (kind == "Ingress")
                        foreach (var rule in doc["spec"]?["rules"]?.Items ?? [])
                            if (rule["host"]?.Scalar is { } host && !host.Contains("{{")) meta["ingressHosts"] = meta.TryGetValue("ingressHosts", out var h) ? h + "," + host : host;
                }
                meta["iac"] = "kubernetes";
                meta["resources"] = Truncate(string.Join(",", kinds), 800);
                break;
        }
        AddUnique(result.ProfileHints.ConfigFiles, document.Path);
        result.Symbols.Add(ManifestKit.ConfigSymbol(document, "infrastructure", meta));
        return result;
    }

    private static void InfraDb(AnalysisResult result, string type)
    {
        var t = type.ToLowerInvariant();
        if (t.Contains("postgres")) AddUnique(result.ProfileHints.Databases, "PostgreSQL");
        else if (t.Contains("mysql")) AddUnique(result.ProfileHints.Databases, "MySQL");
        else if (t.Contains("sql") && (t.Contains("mssql") || t.Contains("microsoft.sql") || t.Contains("sql_server") || t.Contains("sql_database"))) AddUnique(result.ProfileHints.Databases, "SQL Server");
        else if (t.Contains("cosmos") || t.Contains("documentdb")) AddUnique(result.ProfileHints.Databases, "Cosmos DB");
        else if (t.Contains("redis")) AddUnique(result.ProfileHints.Databases, "Redis");
        else if (t.Contains("dynamodb")) AddUnique(result.ProfileHints.Databases, "DynamoDB");
        else if (t.Contains("servicebus")) AddUnique(result.ProfileHints.Frameworks, "Azure Service Bus");
    }

    [GeneratedRegex(@"(?m)^apiVersion:\s*[\w./-]+")]
    private static partial Regex K8sMarkerRegex();
    [GeneratedRegex(@"(?m)^\s*resource\s+(?<sym>\w+)\s+'(?<type>[^@']+)@[^']*'")]
    private static partial Regex BicepResourceRegex();
    [GeneratedRegex(@"(?m)^\s*(?<kind>resource|data)\s+""(?<type>[\w-]+)""\s+""(?<name>[\w-]+)""|^\s*(?<kind>module)\s+""(?<type>[\w-]+)""")]
    private static partial Regex TerraformRegex();
}

// ====================================================================== Protocol Buffers

/// <summary>.proto files: gRPC services/rpcs and messages. Proto files are shared by providers and consumers, so they meet at a Contract node.</summary>
public sealed partial class ProtoAnalyzer : ILanguageAnalyzer
{
    public string Name => "protobuf";
    public bool CanAnalyze(SourceDocument document) => document.Language == "protobuf";

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var text = document.Content;
        var lex = Lexer.Lex(text, LexStyle.CLike);
        var lines = new LineMap(text);
        var code = lex.Code;
        var pkg = PackageRegex().Match(code) is { Success: true } pm ? pm.Groups[1].Value : FileStem(document.Path);
        foreach (Match m in BlockRegex().Matches(code))
        {
            var kw = m.Groups["kw"].Value;
            var name = m.Groups["name"].Value;
            var open = m.Index + m.Length - 1;
            var close = lex.MatchClose(open);
            if (close < 0) continue;
            var startLine = lines.LineOf(m.Index);
            var endLine = lines.LineOf(close);
            var body = code[(open + 1)..close];
            var fqn = $"{pkg}.{name}";
            switch (kw)
            {
                case "service":
                    result.Symbols.Add(new ExtractedSymbol(SymbolKind.Interface, name, fqn, startLine, endLine, Cap(lines.Slice(text, startLine, endLine)), $"service {name}", pkg, null, new() { ["grpc"] = "true" }));
                    result.Facts.Add(Contract($"grpc:{fqn}", startLine, $"service {fqn}"));
                    foreach (Match r in RpcRegex().Matches(body))
                    {
                        var rl = lines.LineOf(open + 1 + r.Index);
                        result.Symbols.Add(new ExtractedSymbol(SymbolKind.Method, r.Groups["name"].Value, $"{fqn}.{r.Groups["name"].Value}", rl, rl, Regex.Replace(text.Substring(open + 1 + r.Index, r.Length), @"\s+", " "),
                            Regex.Replace(r.Value, @"\s+", " ").Trim(), fqn, null, new() { ["requestTypes"] = r.Groups["req"].Value, ["responseTypes"] = r.Groups["res"].Value, ["grpc"] = "true" }));
                    }
                    break;
                case "message":
                    var fields = string.Join(",", FieldRegex().Matches(body).Select(f => $"{f.Groups["name"].Value}:{f.Groups["type"].Value}"));
                    result.Symbols.Add(new ExtractedSymbol(SymbolKind.MessageContract, name, fqn, startLine, endLine, Cap(lines.Slice(text, startLine, endLine)), $"message {name}", pkg, null,
                        new() { ["properties"] = Truncate(fields, 1500), ["dto"] = "true" }));
                    break;
                case "enum":
                    result.Symbols.Add(new ExtractedSymbol(SymbolKind.Enum, name, fqn, startLine, endLine, Cap(lines.Slice(text, startLine, endLine)), $"enum {name}", pkg));
                    break;
            }
        }
        AddUnique(result.ProfileHints.Frameworks, "gRPC");
        return result;
    }

    [GeneratedRegex(@"(?m)^\s*package\s+([\w.]+)\s*;")]
    private static partial Regex PackageRegex();
    [GeneratedRegex(@"\b(?<kw>service|message|enum)\s+(?<name>\w+)\s*\{")]
    private static partial Regex BlockRegex();
    [GeneratedRegex(@"\brpc\s+(?<name>\w+)\s*\(\s*(?:stream\s+)?(?<req>[\w.]+)\s*\)\s*returns\s*\(\s*(?:stream\s+)?(?<res>[\w.]+)\s*\)")]
    private static partial Regex RpcRegex();
    [GeneratedRegex(@"(?m)^\s*(?:repeated\s+|optional\s+)?(?<type>[\w.<>, ]+?)\s+(?<name>\w+)\s*=\s*\d+")]
    private static partial Regex FieldRegex();
}
