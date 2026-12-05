using System.Text.RegularExpressions;
using ContextColony.Infrastructure.AI;

namespace ContextColony.Infrastructure.Knowledge;

/// <summary>
/// Parsed search/task text. Engineers (and agents) mix prose with code identifiers: "add a discount field to
/// OrderCreatedEvent and the POST /api/orders handler". Each part needs a different retrieval channel —
/// prose → full-text + semantic, identifiers → exact/fuzzy name match, routes → endpoint lookup.
/// </summary>
public sealed record QueryAnalysis(
    string Text,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> Identifiers,
    IReadOnlyList<(string Method, string Route)> Endpoints,
    IReadOnlyList<string> Paths)
{
    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "a","an","the","and","or","but","of","to","in","on","for","is","are","was","were","be","been","by","with","as","at","it","its",
        "this","that","these","those","from","we","i","you","our","my","me","us","they","them","how","what","when","where","which","who",
        "why","do","does","did","should","would","could","can","will","shall","may","might","must","if","then","else","into","about",
        "add","adding","make","need","needs","want","please","there","here","so","not","no","yes","all","any","some","also","just","like",
        "get","set","use","using","used","new","change","changes","update","updating","fix","implement","support","after","before","via",
        "task","code","file","files","work","way","ensure","existing","currently",
    };

    private static readonly Regex Word = new(@"[A-Za-z_][A-Za-z0-9_]*|\d+", RegexOptions.Compiled);
    private static readonly Regex EndpointRx = new(@"\b(GET|POST|PUT|PATCH|DELETE|HEAD|OPTIONS)\s+(/[^\s'""`,;)]*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RouteRx = new(@"(?<![\w.])/(?:[A-Za-z0-9_{}:.\-]+/?)+", RegexOptions.Compiled);
    private static readonly Regex PathRx = new(@"[A-Za-z0-9_.\-]+(?:/[A-Za-z0-9_.\-]+)*\.[A-Za-z0-9]{1,6}\b", RegexOptions.Compiled);
    private static readonly Regex BacktickRx = new(@"`([^`\n]{2,120})`", RegexOptions.Compiled);
    private static readonly Regex IdentifierRx = new(
        @"\b(?:[A-Z][a-z0-9]+(?:[A-Z][A-Za-z0-9]*)+|[a-z][a-z0-9]*(?:[A-Z][A-Za-z0-9]*)+|[A-Za-z][A-Za-z0-9]*(?:_[A-Za-z0-9]+)+|[a-z][a-z0-9]*(?:-[a-z0-9]+)+|[A-Z][A-Za-z0-9]*(?:\.[A-Z][A-Za-z0-9]*)+)\b",
        RegexOptions.Compiled);
    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs","ts","tsx","js","jsx","py","go","java","kt","rb","php","rs","sql","json","yaml","yml","md","xml","csproj","toml","proto","graphql","sh","ps1","tf","razor","cshtml","vue","svelte","swift","scala","cfg","ini","env","config","props",
    };

    public static QueryAnalysis Analyze(string? text, IEnumerable<string>? extraHints = null)
    {
        var t = (text ?? "").Trim();
        if (t.Length > 4000) t = t[..4000];
        var hints = (extraHints ?? []).Where(h => !string.IsNullOrWhiteSpace(h)).ToList();
        var all = hints.Count > 0 ? t + "\n" + string.Join("\n", hints) : t;

        var endpoints = EndpointRx.Matches(all).Select(m => (m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value.TrimEnd('.', '/') is { Length: > 0 } r ? r : "/")).Distinct().ToList();

        var identifiers = new List<string>();
        void AddId(string s)
        {
            s = s.Trim().Trim('.', ',', ':', ';', '(', ')', '"', '\'');
            if (s.Length < 3 || s.Length > 200 || Stop.Contains(s)) return;
            if (!identifiers.Contains(s, StringComparer.OrdinalIgnoreCase)) identifiers.Add(s);
        }
        foreach (Match m in BacktickRx.Matches(all)) AddId(m.Groups[1].Value);
        foreach (Match m in IdentifierRx.Matches(all)) AddId(m.Value);

        var paths = new List<string>();
        foreach (Match m in PathRx.Matches(all))
        {
            var ext = m.Value[(m.Value.LastIndexOf('.') + 1)..];
            if (FileExtensions.Contains(ext) && !paths.Contains(m.Value)) paths.Add(m.Value);
        }
        foreach (var h in hints) if (!paths.Contains(h) && (h.Contains('/') || h.Contains('.'))) paths.Add(h.Replace('\\', '/'));
        foreach (Match m in RouteRx.Matches(all))
            if (m.Value.Length > 2 && !paths.Any(p => p.EndsWith(m.Value, StringComparison.Ordinal))) AddId(m.Value.TrimEnd('/'));
        foreach (var p in paths) AddId(Path.GetFileNameWithoutExtension(p));

        var keywords = new List<string>();
        void AddKw(string w)
        {
            w = w.ToLowerInvariant();
            if (w.Length < 2 || Stop.Contains(w) || keywords.Contains(w)) return;
            if (w.All(char.IsDigit) && w.Length < 3) return;
            keywords.Add(w);
        }
        foreach (Match m in Word.Matches(all))
        {
            var parts = HashEmbedder.SplitIdentifier(m.Value);
            if (parts.Count > 1) foreach (var p in parts) AddKw(p);
            AddKw(m.Value);
            if (keywords.Count >= 32) break;
        }

        return new QueryAnalysis(t, keywords, identifiers.Take(16).ToList(), endpoints, paths.Take(16).ToList());
    }

    /// <summary>OR-query for to_tsquery: "order:* | created:* | event:*" (prefix match only for longer terms).</summary>
    public string OrTsQuery(bool prefix)
    {
        var terms = Keywords.Select(k => new string(k.Where(char.IsLetterOrDigit).ToArray())).Where(k => k.Length >= 2).Distinct().Take(24)
            .Select(k => prefix && k.Length >= 4 ? k + ":*" : k).ToList();
        return string.Join(" | ", terms);
    }

    /// <summary>Normalized form used to group equivalent questions for gap detection.</summary>
    public static string Normalize(string? query)
    {
        var a = Analyze(query);
        var kws = a.Keywords.Where(k => k.Length > 1).Select(HashEmbedder.SplitIdentifier).SelectMany(x => x).Distinct().Order(StringComparer.Ordinal).ToList();
        var s = string.Join(' ', kws);
        if (s.Length == 0) s = (query ?? "").Trim().ToLowerInvariant();
        return s.Length > 300 ? s[..300] : s;
    }
}
