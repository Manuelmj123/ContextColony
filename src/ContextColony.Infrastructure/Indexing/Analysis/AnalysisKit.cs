using System.Text;
using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>Maps character offsets to 1-based line numbers (binary search over line starts).</summary>
public sealed class LineMap
{
    private readonly int[] _starts;
    private readonly int _length;

    public LineMap(string text)
    {
        var list = new List<int>(text.Length / 32 + 1) { 0 };
        for (var i = 0; i < text.Length; i++) if (text[i] == '\n') list.Add(i + 1);
        _starts = [.. list];
        _length = text.Length;
    }

    public int LineCount => _starts.Length;

    public int LineOf(int offset)
    {
        var idx = Array.BinarySearch(_starts, Math.Clamp(offset, 0, Math.Max(0, _length)));
        if (idx < 0) idx = ~idx - 1;
        return idx + 1;
    }

    public int StartOf(int line) => _starts[Math.Clamp(line - 1, 0, _starts.Length - 1)];
    public int EndOf(int line) => line >= _starts.Length ? _length : _starts[line] - 1;

    public string Slice(string text, int startLine, int endLine)
    {
        var s = StartOf(startLine);
        var e = endLine >= _starts.Length ? text.Length : _starts[Math.Max(endLine, startLine)];
        return text[s..Math.Min(e, text.Length)].TrimEnd('\r', '\n');
    }
}

/// <summary>Shared helpers for analyzers: content capping, route/URL/SQL heuristics and fact construction.</summary>
public static partial class AnalysisKit
{
    public const int MaxContentChars = 8 * 1024;

    /// <summary>
    /// Caps symbol content to ~8KB keeping the head (signature, docs, first statements) and the tail (return/closing logic).
    /// Retrieval chunks must be bounded so one giant class cannot eat an agent's whole token budget.
    /// </summary>
    public static string Cap(string content, int max = MaxContentChars)
    {
        if (content.Length <= max) return content;
        var head = content[..(max * 2 / 3)];
        var tail = content[^(max / 4)..];
        var omittedLines = content[head.Length..^tail.Length].Count(c => c == '\n');
        return $"{head}\n/* … {omittedLines} lines omitted … */\n{tail}";
    }

    public static string Truncate(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..max];

    // ------------------------------------------------------------------ routes & URLs

    private static readonly string[] StaticAssetExtensions =
        [".js", ".mjs", ".css", ".scss", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".ico", ".html", ".htm", ".woff", ".woff2", ".ttf", ".map", ".md", ".txt", ".tsx", ".ts", ".py", ".cs", ".go"];

    /// <summary>
    /// Cleans a route string found on the consumer side: drops a leading base-URL placeholder
    /// (<c>${API_URL}/api/x</c>, <c>{BASE}/api/x</c>, <c>%s/api/x</c>), turns printf placeholders into <c>{}</c>.
    /// Returns null when the text does not look like an HTTP route.
    /// </summary>
    public static string? CleanConsumerRoute(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var r = raw.Trim();
        // `${API_BASE}Auth/Login`: a base URL that already ends in "/" glued to a relative path
        var glued = GluedBasePlaceholderRegex().Match(r);
        if (glued.Success) r = "/" + r[glued.Length..];
        // leading placeholder = base url
        r = LeadingPlaceholderRegex().Replace(r, "");
        r = PrintfRegex().Replace(r, "{}");
        if (!LooksLikeRoute(r)) return null;
        return r;
    }

    public static bool LooksLikeRoute(string s)
    {
        if (s.Length < 2 || s.Length > 300) return false;
        if (s.Any(char.IsWhiteSpace)) return false;
        if (s.StartsWith("//", StringComparison.Ordinal) || s.StartsWith("./", StringComparison.Ordinal) || s.StartsWith("../", StringComparison.Ordinal)) return false;
        if (s.Contains('*') || s.Contains('\\') || s.Contains('<') && !s.Contains('>')) return false;
        if (MimeRegex().IsMatch(s)) return false;
        var lower = s.ToLowerInvariant();
        var pathOnly = lower;
        var q = pathOnly.IndexOfAny(['?', '#']);
        if (q >= 0) pathOnly = pathOnly[..q];
        foreach (var ext in StaticAssetExtensions) if (pathOnly.EndsWith(ext, StringComparison.Ordinal)) return false;
        if (lower.StartsWith("http://", StringComparison.Ordinal) || lower.StartsWith("https://", StringComparison.Ordinal)) return true;
        if (s[0] == '/') return s.Length > 1 && (char.IsLetterOrDigit(s[1]) || s[1] is '{' or '_' or '$' or ':');
        // relative "api/orders"
        return RelativeRouteRegex().IsMatch(s);
    }

    /// <summary>Host of an absolute http(s) URL, or null.</summary>
    public static string? HostOf(string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        var start = url.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = url.IndexOfAny(['/', '?', '#'], start);
        var authority = end < 0 ? url[start..] : url[start..end];
        var at = authority.LastIndexOf('@');
        if (at >= 0) authority = authority[(at + 1)..];
        var colon = authority.LastIndexOf(':');
        if (colon > 0 && !authority.EndsWith(']')) authority = authority[..colon];
        authority = authority.Trim().ToLowerInvariant();
        if (authority.Length == 0 || authority.Contains('{') || authority.Contains('$') || authority.Contains('%')) return null;
        return authority;
    }

    public enum HostClass { Ignore, InternalService, External }

    private static readonly string[] IgnoredHostSuffixes =
    [
        "localhost", "example.com", "example.org", "example.net", "w3.org", "schema.org", "json-schema.org", "schemas.microsoft.com",
        "schemas.xmlsoap.org", "github.com", "githubusercontent.com", "gitlab.com", "learn.microsoft.com", "docs.microsoft.com", "aka.ms",
        "go.microsoft.com", "nuget.org", "npmjs.com", "npmjs.org", "pypi.org", "swagger.io", "openapis.org", "apache.org", "mozilla.org",
        "developer.mozilla.org", "stackoverflow.com", "wikipedia.org", "creativecommons.org", "opensource.org", "readthedocs.io", "readthedocs.org",
        "spdx.org", "fonts.googleapis.com", "fonts.gstatic.com", "reactjs.org", "react.dev", "vitejs.dev", "nextjs.org", "golang.org", "go.dev",
        "python.org", "docker.com", "docker.io", "mcr.microsoft.com", "shields.io", "img.shields.io", "badge.fury.io", "xmlsoap.org", "purl.org",
        "jsonplaceholder.typicode.com", "tempuri.org", "contoso.com", "fabrikam.com", "test", "invalid", "local", "internal.test",
    ];

    /// <summary>
    /// Separates real integrations from noise: docs/schema hosts and loopback are ignored, dot-less hosts
    /// (docker-compose / k8s service names such as <c>orders-api</c>) are internal services, the rest external.
    /// </summary>
    public static HostClass ClassifyHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return HostClass.Ignore;
        if (host is "127.0.0.1" or "0.0.0.0" or "::1" or "[::1]" or "host.docker.internal" || host.StartsWith("127.", StringComparison.Ordinal)) return HostClass.Ignore;
        if (IpRegex().IsMatch(host)) return HostClass.Ignore;
        foreach (var s in IgnoredHostSuffixes)
            if (host == s || host.EndsWith("." + s, StringComparison.Ordinal)) return HostClass.Ignore;
        if (host.EndsWith(".svc.cluster.local", StringComparison.Ordinal) || host.EndsWith(".svc", StringComparison.Ordinal))
            return HostClass.InternalService;
        if (!host.Contains('.')) return HostClass.InternalService;
        return HostClass.External;
    }

    /// <summary>For an internal host like <c>orders-api.default.svc.cluster.local</c> return the service name <c>orders-api</c>.</summary>
    public static string ServiceNameOf(string host) => host.Split('.')[0];

    /// <summary>PascalCase message type → kebab-case topic name (<c>OrderCreated</c> → <c>order-created</c>).</summary>
    public static string Kebab(string typeName)
    {
        var name = typeName;
        var lt = name.IndexOf('<');
        if (lt >= 0) name = name[..lt];
        var dot = name.LastIndexOf('.');
        if (dot >= 0) name = name[(dot + 1)..];
        var sb = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c) && i > 0 && (char.IsLower(name[i - 1]) || i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1])))
                sb.Append('-');
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString().Replace("_", "-");
    }

    /// <summary>Combines a route prefix and template the way ASP.NET/Express/Spring do.</summary>
    public static string CombineRoute(string? prefix, string? template)
    {
        var t = (template ?? "").Trim();
        if (t.StartsWith("~/", StringComparison.Ordinal)) return "/" + t[2..].TrimStart('/');
        var p = (prefix ?? "").Trim().Trim('/');
        t = t.Trim('/');
        var combined = p.Length == 0 ? t : t.Length == 0 ? p : p + "/" + t;
        return "/" + combined;
    }

    // ------------------------------------------------------------------ SQL

    public sealed record SqlRef(GraphEdgeKind Kind, string Name, int Offset);

    private static readonly HashSet<string> SqlNonTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "where", "lateral", "unnest", "dual", "generate_series", "information_schema", "pg_catalog", "sys", "values",
        "set", "the", "a", "an", "and", "or", "jsonb_array_elements", "json_each", "jsonb_each", "openjson", "table", "into", "only",
    };

    public static bool LooksLikeSql(string s) => s.Length >= 8 && SqlStartRegex().IsMatch(s);

    /// <summary>Table/procedure references in a SQL statement. Writes are found first so <c>DELETE FROM x</c> is not also counted as a read.</summary>
    public static List<SqlRef> ExtractSql(string sql)
    {
        var refs = new List<SqlRef>();
        foreach (Match m in SqlWriteRegex().Matches(sql)) Add(GraphEdgeKind.Writes, m.Groups["t"]);
        foreach (Match m in SqlReadRegex().Matches(sql)) Add(GraphEdgeKind.Reads, m.Groups["t"]);
        foreach (Match m in SqlExecRegex().Matches(sql)) Add(GraphEdgeKind.Calls, m.Groups["t"]);
        return refs;

        void Add(GraphEdgeKind kind, Group g)
        {
            var name = g.Value.Trim();
            if (name.Length == 0 || name.StartsWith('@') || name.StartsWith('#') || name.StartsWith('$') || name.StartsWith(':')) return;
            var bare = GraphKeys.NormalizeTable(name);
            var lastPart = bare.Split('.')[^1];
            if (SqlNonTables.Contains(lastPart) || SqlNonTables.Contains(bare) || lastPart.Length < 2 || bare.StartsWith("pg_", StringComparison.Ordinal)) return;
            if (char.IsDigit(lastPart[0])) return;
            if (refs.Any(r => r.Kind == kind && GraphKeys.NormalizeTable(r.Name) == bare)) return;
            refs.Add(new SqlRef(kind, name.Trim('"', '`'), g.Index));
        }
    }

    // ------------------------------------------------------------------ facts

    public static GraphFact Exposes(string method, string route, int line, string evidence, Dictionary<string, string>? meta = null, double confidence = 1.0) =>
        new(null, GraphNodeKind.Repository, null, GraphEdgeKind.Exposes, GraphKeys.Endpoint(method, route), GraphNodeKind.Endpoint,
            $"{Method(method)} {GraphKeys.NormalizeRoute(route)}", confidence, line, Truncate(evidence, 300), EndpointMeta(method, route, meta));

    public static GraphFact Consumes(string method, string route, int line, string evidence, Dictionary<string, string>? meta = null, double confidence = 0.9) =>
        new(null, GraphNodeKind.Repository, null, GraphEdgeKind.Consumes, GraphKeys.Endpoint(method, route), GraphNodeKind.Endpoint,
            $"{Method(method)} {GraphKeys.NormalizeRoute(route)}", confidence, line, Truncate(evidence, 300), EndpointMeta(method, route, meta));

    public static GraphFact Table(GraphEdgeKind kind, string table, int line, string evidence, double confidence = 0.9) =>
        new(null, GraphNodeKind.Repository, null, kind, GraphKeys.Table(table), GraphNodeKind.Table, GraphKeys.NormalizeTable(table), confidence, line, Truncate(evidence, 300));

    public static GraphFact StoredProcedure(string name, int line, string evidence, GraphEdgeKind kind = GraphEdgeKind.Calls, double confidence = 0.9) =>
        new(null, GraphNodeKind.Repository, null, kind, GraphKeys.StoredProcedure(name), GraphNodeKind.StoredProcedure, GraphKeys.NormalizeTable(name), confidence, line, Truncate(evidence, 300));

    public static GraphFact Topic(bool publish, string name, int line, string evidence, double confidence = 0.85) =>
        new(null, GraphNodeKind.Repository, null, publish ? GraphEdgeKind.Publishes : GraphEdgeKind.Subscribes, GraphKeys.Topic(name), GraphNodeKind.Topic, name.Trim(), confidence, line, Truncate(evidence, 300));

    public static GraphFact External(string host, int line, string evidence, double confidence = 0.8) =>
        new(null, GraphNodeKind.Repository, null, GraphEdgeKind.Calls, GraphKeys.External(host), GraphNodeKind.ExternalService, host, confidence, line, Truncate(evidence, 300));

    public static GraphFact Service(string name, int line, string evidence, GraphEdgeKind kind = GraphEdgeKind.Calls, double confidence = 0.75) =>
        new(null, GraphNodeKind.Repository, null, kind, GraphKeys.Service(name), GraphNodeKind.Service, name.Trim().ToLowerInvariant(), confidence, line, Truncate(evidence, 300));

    public static GraphFact Package(string ecosystem, string name, string? version, int line, string evidence) =>
        new(null, GraphNodeKind.Repository, null, GraphEdgeKind.DependsOn, GraphKeys.Package(ecosystem, name), GraphNodeKind.Package, $"{ecosystem.ToLowerInvariant()}:{name.Trim()}", 1.0, line, Truncate(evidence, 300),
            version is null ? new() { ["ecosystem"] = ecosystem.ToLowerInvariant() } : new() { ["ecosystem"] = ecosystem.ToLowerInvariant(), ["version"] = version });

    public static GraphFact Database(string name, int line, string evidence, Dictionary<string, string>? meta = null) =>
        new(null, GraphNodeKind.Repository, null, GraphEdgeKind.DependsOn, GraphKeys.Database(name), GraphNodeKind.Database, name.Trim(), 0.9, line, Truncate(evidence, 300), meta);

    public static GraphFact Infra(string name, int line, string evidence, GraphEdgeKind kind = GraphEdgeKind.DeploysWith, Dictionary<string, string>? meta = null, double confidence = 0.9) =>
        new(null, GraphNodeKind.Repository, null, kind, GraphKeys.Infrastructure(name), GraphNodeKind.Infrastructure, name.Trim(), confidence, line, Truncate(evidence, 300), meta);

    public static GraphFact Contract(string name, int line, string evidence, GraphEdgeKind kind = GraphEdgeKind.References) =>
        new(null, GraphNodeKind.Repository, null, kind, GraphKeys.Contract(name), GraphNodeKind.Contract, name.Trim(), 0.9, line, Truncate(evidence, 300));

    private static string Method(string m) => string.IsNullOrWhiteSpace(m) ? "ANY" : m.Trim().ToUpperInvariant();

    private static Dictionary<string, string> EndpointMeta(string method, string route, Dictionary<string, string>? extra)
    {
        var d = new Dictionary<string, string> { ["method"] = Method(method), ["route"] = GraphKeys.NormalizeRoute(route) };
        if (extra != null) foreach (var (k, v) in extra) if (!string.IsNullOrEmpty(v)) d[k] = v;
        return d;
    }

    /// <summary>Facts for a URL string literal: external integration or internal service (+ consumed endpoint when it has a path).</summary>
    public static void AddUrlFacts(AnalysisResult result, string url, int line, string evidence, bool asEndpoint)
    {
        var host = HostOf(url);
        if (host is null) return;
        switch (ClassifyHost(host))
        {
            case HostClass.External:
                result.Facts.Add(External(host, line, evidence));
                if (!result.ProfileHints.ExternalIntegrations.Contains(host)) result.ProfileHints.ExternalIntegrations.Add(host);
                break;
            case HostClass.InternalService:
                result.Facts.Add(Service(ServiceNameOf(host), line, evidence));
                if (asEndpoint)
                {
                    var route = GraphKeys.NormalizeRoute(url);
                    if (route.Length > 1) result.Facts.Add(Consumes("ANY", route, line, evidence, new() { ["service"] = ServiceNameOf(host) }, 0.6));
                }
                break;
        }
    }

    /// <summary>Common string-literal scan used by regex analyzers: SQL statements and URLs.</summary>
    public static void ScanStringLiterals(AnalysisResult result, LexResult lex, LineMap lines, string path)
    {
        foreach (var s in lex.Strings)
        {
            var v = s.Value;
            if (v.Length < 8) continue;
            var line = lines.LineOf(s.Start);
            if (LooksLikeSql(v))
                AddSqlFacts(result, v, line);
            else if (v.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || v.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                AddUrlFacts(result, v, line, TrimEvidence(lex.Text, s.Start), asEndpoint: false);
        }
    }

    public static void AddSqlFacts(AnalysisResult result, string sql, int line)
    {
        var evidence = Truncate(Regex.Replace(sql, @"\s+", " ").Trim(), 200);
        foreach (var r in ExtractSql(sql))
        {
            if (r.Kind == GraphEdgeKind.Calls) result.Facts.Add(StoredProcedure(r.Name, line, evidence));
            else result.Facts.Add(Table(r.Kind, r.Name, line, evidence, 0.85));
        }
    }

    /// <summary>The source line containing <paramref name="offset"/>, trimmed — used as edge evidence.</summary>
    public static string TrimEvidence(string text, int offset)
    {
        offset = Math.Clamp(offset, 0, Math.Max(0, text.Length - 1));
        if (text.Length == 0) return "";
        var s = text.LastIndexOf('\n', offset);
        var e = text.IndexOf('\n', offset);
        var line = text[(s + 1)..(e < 0 ? text.Length : e)].Trim();
        return Truncate(line, 240);
    }

    public static void AddUnique(List<string> list, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (!list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
    }

    public static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    public static string FileStem(string path)
    {
        var f = FileName(path);
        var dot = f.IndexOf('.');
        return dot > 0 ? f[..dot] : f;
    }

    [GeneratedRegex(@"^(?:\$\{[^}]*\}|\{[^}]*\}|%[sv])(?=/|$)")]
    private static partial Regex LeadingPlaceholderRegex();
    // only placeholders named like a base URL qualify, so `${user}profile` is not taken for a route
    [GeneratedRegex(@"^\$\{\s*(?:this\.)?[\w$.]*(?:base|url|uri|host|endpoint|root|origin)[\w$]*\s*\}(?=[A-Za-z_])", RegexOptions.IgnoreCase)]
    private static partial Regex GluedBasePlaceholderRegex();
    [GeneratedRegex(@"%[sdvq]")]
    private static partial Regex PrintfRegex();
    [GeneratedRegex(@"^(application|text|image|audio|video|multipart|font|message|model)/", RegexOptions.IgnoreCase)]
    private static partial Regex MimeRegex();
    [GeneratedRegex(@"^(?:api|v\d+|graphql|rest|internal|public|admin|auth|health)(?:/[\w\-{}$.:]*)*$", RegexOptions.IgnoreCase)]
    private static partial Regex RelativeRouteRegex();
    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}$")]
    private static partial Regex IpRegex();
    // Procedure calls are matched strictly because UI copy is full of "Call list", "CALL ROW", "Execute payment":
    // EXEC/EXECUTE must be all upper or all lower case, and CALL needs the parenthesised argument list SQL requires.
    private const string ExecKeyword = @"(?-i:EXEC(?:UTE)?|exec(?:ute)?)";
    private const string CallKeyword = @"(?-i:CALL|call)";

    [GeneratedRegex(@"^\s*(?:(?:SELECT|INSERT|UPDATE|DELETE|WITH|MERGE|TRUNCATE|UPSERT)\b[\s\S]*?\b(?:FROM|INTO|SET|TABLE|USING)\b|" + ExecKeyword + @"\s+[\w\[\]"".]+|" + CallKeyword + @"\s+[\w\[\]"".]+\s*\()", RegexOptions.IgnoreCase)]
    private static partial Regex SqlStartRegex();

    private const string SqlIdent = @"(?<t>(?:[\[""`]?[A-Za-z_][\w$]*[\]""`]?\.){0,2}[\[""`]?[A-Za-z_#@][\w$]*[\]""`]?)";
    [GeneratedRegex(@"\b(?:INSERT\s+(?:INTO\s+)?|UPDATE\s+(?=\S+\s+SET\b)|DELETE\s+FROM\s+|MERGE\s+(?:INTO\s+)?|TRUNCATE\s+(?:TABLE\s+)?|UPSERT\s+INTO\s+)" + SqlIdent, RegexOptions.IgnoreCase)]
    private static partial Regex SqlWriteRegex();
    [GeneratedRegex(@"(?<!DELETE\s+)\b(?:FROM|JOIN)\s+" + SqlIdent, RegexOptions.IgnoreCase)]
    private static partial Regex SqlReadRegex();
    [GeneratedRegex(@"\b(?:" + ExecKeyword + @"\s+(?!sp_executesql\b)" + SqlIdent + "|" + CallKeyword + @"\s+" + SqlIdent + @"(?=\s*\())", RegexOptions.IgnoreCase)]
    private static partial Regex SqlExecRegex();
}
