using System.Text.RegularExpressions;

namespace ContextColony.Application.Indexing;

/// <summary>
/// Canonical graph node keys. Normalization is what lets an endpoint exposed by one repository
/// match the HTTP call made by another, or two services touching the same table.
/// </summary>
public static partial class GraphKeys
{
    public static string Repository(Guid id) => $"repo:{id}";
    public static string Service(string name) => $"service:{Norm(name)}";

    /// <summary>"GET", "/api/Orders/{id:int}" → "endpoint:GET /api/orders/{}"</summary>
    public static string Endpoint(string method, string route) => $"endpoint:{(string.IsNullOrWhiteSpace(method) ? "ANY" : method.Trim().ToUpperInvariant())} {NormalizeRoute(route)}";

    public static string Database(string name) => $"db:{Norm(name)}";
    public static string Table(string name) => $"table:{NormalizeTable(name)}";
    public static string StoredProcedure(string name) => $"sproc:{NormalizeTable(name)}";
    public static string Topic(string name) => $"topic:{Norm(name)}";
    public static string External(string hostOrName) => $"external:{Norm(hostOrName)}";
    public static string Package(string ecosystem, string name) => $"package:{ecosystem.ToLowerInvariant()}:{name.Trim().ToLowerInvariant()}";
    public static string Infrastructure(string name) => $"infra:{Norm(name)}";
    public static string Contract(string name) => $"contract:{name.Trim()}";

    public static string NormalizeRoute(string route)
    {
        if (string.IsNullOrWhiteSpace(route)) return "/";
        var r = route.Trim();
        // strip scheme/host and query string
        var schemeIdx = r.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            var pathStart = r.IndexOf('/', schemeIdx + 3);
            r = pathStart >= 0 ? r[pathStart..] : "/";
        }
        var q = r.IndexOfAny(['?', '#']);
        if (q >= 0) r = r[..q];
        r = r.Replace('\\', '/');
        // template params: {id}, {id:int}, :id, <id>, ${id}, [id]
        r = TemplateRegex().Replace(r, "{}");
        r = r.ToLowerInvariant().TrimEnd('/');
        if (!r.StartsWith('/')) r = "/" + r;
        r = MultiSlashRegex().Replace(r, "/");
        return r.Length == 0 ? "/" : r;
    }

    public static string NormalizeTable(string name)
    {
        var n = name.Trim().Trim('"', '`', '[', ']').Replace("].[", ".").Replace("\".\"", ".");
        n = n.Replace("[", "").Replace("]", "").Replace("\"", "").Replace("`", "");
        // drop default schemas
        foreach (var schema in new[] { "dbo.", "public." })
            if (n.StartsWith(schema, StringComparison.OrdinalIgnoreCase)) n = n[schema.Length..];
        return n.ToLowerInvariant();
    }

    private static string Norm(string s) => s.Trim().ToLowerInvariant();

    [GeneratedRegex(@"\$\{[^}]*\}|\{[^}]*\}|:[A-Za-z_][A-Za-z0-9_]*|<[^>]+>|\[[A-Za-z_][^\]]*\]")]
    private static partial Regex TemplateRegex();

    [GeneratedRegex("/{2,}")]
    private static partial Regex MultiSlashRegex();
}
