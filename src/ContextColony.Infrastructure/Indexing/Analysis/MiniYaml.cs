using System.Text;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>A YAML node: scalar, mapping or sequence, with the 1-based line it started on (for evidence).</summary>
public sealed class YNode
{
    public int Line { get; init; }
    public string? Scalar { get; init; }
    public List<KeyValuePair<string, YNode>>? Map { get; init; }
    public List<YNode>? Seq { get; init; }

    public YNode? this[string key] => Map?.FirstOrDefault(kv => kv.Key == key).Value;
    public IEnumerable<YNode> Items => Seq ?? (IEnumerable<YNode>)[];
    public IEnumerable<KeyValuePair<string, YNode>> Entries => Map ?? (IEnumerable<KeyValuePair<string, YNode>>)[];

    /// <summary>Scalar value, or the scalars of a sequence joined by ' ' (docker-compose allows both forms).</summary>
    public string? Text => Scalar ?? (Seq is null ? null : string.Join(" ", Seq.Select(s => s.Scalar).Where(s => s != null)));

    /// <summary>Sequence of scalars, a single scalar, or the keys of a mapping (e.g. compose depends_on in both forms).</summary>
    public IEnumerable<string> Strings => Seq?.Select(s => s.Scalar).Where(s => s != null).Cast<string>()
                                          ?? (Scalar != null ? [Scalar] : Map?.Select(kv => kv.Key) ?? []);
}

/// <summary>
/// Minimal block-YAML reader covering what manifests use in practice (mappings, sequences, inline/flow
/// collections, quoted scalars, block scalars, multi-document streams). Not a full YAML 1.2 implementation —
/// anchors/aliases/tags are read as plain scalars — but it is total: malformed input degrades, never throws.
/// We avoid a YAML package because analyzers must be dependency-light and fully under our control.
/// </summary>
public static class MiniYaml
{
    private sealed record L(int Indent, string Content, int Line);

    public static List<YNode> ParseDocuments(string text)
    {
        var docs = new List<YNode>();
        var current = new List<L>();
        var raw = text.Replace("\r", "").Split('\n');
        for (var i = 0; i < raw.Length; i++)
        {
            var line = raw[i];
            if (line.StartsWith("---", StringComparison.Ordinal) && line.TrimEnd().Length == 3 || line.StartsWith("--- ", StringComparison.Ordinal))
            {
                Flush();
                continue;
            }
            if (line.StartsWith("...", StringComparison.Ordinal) && line.Trim() == "...") { Flush(); continue; }
            var content = StripComment(line);
            if (content.Trim().Length == 0) { current.Add(new L(-1, "", i + 1)); continue; }
            var indent = 0;
            while (indent < content.Length && content[indent] == ' ') indent++;
            current.Add(new L(indent, content[indent..].TrimEnd(), i + 1));
        }
        Flush();
        return docs;

        void Flush()
        {
            var lines = current.Where(l => l.Indent >= 0).ToList();
            current = [];
            if (lines.Count == 0) return;
            var idx = 0;
            try
            {
                var node = ParseBlock(lines, ref idx, lines[0].Indent);
                if (node != null) docs.Add(node);
            }
            catch (Exception)
            {
                // malformed yaml: ignore this document
            }
        }
    }

    public static YNode? Parse(string text) => ParseDocuments(text).FirstOrDefault();

    private static string StripComment(string line)
    {
        var inS = false;
        var inD = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\'' && !inD) inS = !inS;
            else if (c == '"' && !inS) inD = !inD;
            else if (c == '#' && !inS && !inD && (i == 0 || line[i - 1] is ' ' or '\t')) return line[..i];
        }
        return line;
    }

    private static YNode? ParseBlock(List<L> lines, ref int i, int indent)
    {
        if (i >= lines.Count) return null;
        var l = lines[i];
        if (IsSeqItem(l.Content)) return ParseSeq(lines, ref i, l.Indent);
        if (SplitKey(l.Content, out _, out _)) return ParseMap(lines, ref i, l.Indent);
        // plain multi-line scalar
        var sb = new StringBuilder(l.Content);
        var line = l.Line;
        i++;
        while (i < lines.Count && lines[i].Indent > indent) { sb.Append(' ').Append(lines[i].Content); i++; }
        return new YNode { Line = line, Scalar = Unquote(sb.ToString()) };
    }

    private static bool IsSeqItem(string content) => content == "-" || content.StartsWith("- ", StringComparison.Ordinal);

    private static YNode ParseSeq(List<L> lines, ref int i, int indent)
    {
        var items = new List<YNode>();
        var startLine = lines[i].Line;
        while (i < lines.Count && lines[i].Indent == indent && IsSeqItem(lines[i].Content))
        {
            var l = lines[i];
            var rest = l.Content.Length > 1 ? l.Content[2..].TrimStart() : "";
            if (rest.Length == 0)
            {
                i++;
                if (i < lines.Count && lines[i].Indent > indent) items.Add(ParseBlock(lines, ref i, lines[i].Indent) ?? new YNode { Line = l.Line });
                else items.Add(new YNode { Line = l.Line, Scalar = null });
                continue;
            }
            if (IsSeqItem(rest) || SplitKey(rest, out _, out _) && !rest.StartsWith('{') && !rest.StartsWith('[') && !rest.StartsWith('"') && !rest.StartsWith('\''))
            {
                // "- key: value" → a mapping starting at column indent + offset of rest
                var offset = l.Content.Length - rest.Length;
                lines[i] = new L(indent + offset, rest, l.Line);
                items.Add(ParseBlock(lines, ref i, indent + offset) ?? new YNode { Line = l.Line });
                continue;
            }
            i++;
            var scalar = rest;
            while (i < lines.Count && lines[i].Indent > indent && !IsSeqItem(lines[i].Content)) { scalar += " " + lines[i].Content; i++; }
            items.Add(ParseInline(scalar, l.Line));
        }
        return new YNode { Line = startLine, Seq = items };
    }

    private static YNode ParseMap(List<L> lines, ref int i, int indent)
    {
        var entries = new List<KeyValuePair<string, YNode>>();
        var startLine = lines[i].Line;
        while (i < lines.Count && lines[i].Indent == indent)
        {
            var l = lines[i];
            if (!SplitKey(l.Content, out var key, out var rest)) { i++; continue; }
            i++;
            YNode value;
            if (rest.Length == 0 || rest.StartsWith('&') && !rest.Contains(' '))
            {
                if (i < lines.Count && lines[i].Indent > indent) value = ParseBlock(lines, ref i, lines[i].Indent) ?? new YNode { Line = l.Line };
                else if (i < lines.Count && lines[i].Indent == indent && IsSeqItem(lines[i].Content)) value = ParseSeq(lines, ref i, indent);
                else value = new YNode { Line = l.Line };
            }
            else if (rest[0] is '|' or '>')
            {
                var sb = new StringBuilder();
                var folded = rest[0] == '>';
                while (i < lines.Count && lines[i].Indent > indent)
                {
                    if (sb.Length > 0) sb.Append(folded ? ' ' : '\n');
                    sb.Append(lines[i].Content);
                    i++;
                }
                value = new YNode { Line = l.Line, Scalar = sb.ToString() };
            }
            else
            {
                var scalar = rest;
                // continuation lines of a plain or flow scalar
                while (i < lines.Count && lines[i].Indent > indent) { scalar += " " + lines[i].Content; i++; }
                value = ParseInline(scalar, l.Line);
            }
            entries.Add(new(key, value));
        }
        return new YNode { Line = startLine, Map = entries };
    }

    private static bool SplitKey(string content, out string key, out string rest)
    {
        key = rest = "";
        if (content.Length == 0 || IsSeqItem(content)) return false;
        int colon;
        if (content[0] is '"' or '\'')
        {
            var close = content.IndexOf(content[0], 1);
            if (close < 0) return false;
            colon = close + 1;
            while (colon < content.Length && content[colon] == ' ') colon++;
            if (colon >= content.Length || content[colon] != ':') return false;
            key = content[1..close];
        }
        else
        {
            if (content[0] is '{' or '[') return false;
            colon = -1;
            for (var k = 0; k < content.Length; k++)
            {
                if (content[k] != ':') continue;
                if (k + 1 == content.Length || content[k + 1] is ' ' or '\t') { colon = k; break; }
            }
            if (colon <= 0) return false;
            key = content[..colon].Trim();
        }
        rest = colon + 1 < content.Length ? content[(colon + 1)..].Trim() : "";
        return true;
    }

    private static YNode ParseInline(string s, int line)
    {
        s = s.Trim();
        if (s.StartsWith('[') && s.EndsWith(']'))
            return new YNode { Line = line, Seq = SplitFlow(s[1..^1]).Select(x => ParseInline(x, line)).ToList() };
        if (s.StartsWith('{') && s.EndsWith('}'))
        {
            var entries = new List<KeyValuePair<string, YNode>>();
            foreach (var part in SplitFlow(s[1..^1]))
            {
                var c = part.IndexOf(':');
                if (c <= 0) continue;
                entries.Add(new(Unquote(part[..c].Trim()), ParseInline(part[(c + 1)..], line)));
            }
            return new YNode { Line = line, Map = entries };
        }
        return new YNode { Line = line, Scalar = Unquote(s) };
    }

    private static IEnumerable<string> SplitFlow(string s)
    {
        var depth = 0;
        var start = 0;
        char quote = '\0';
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c is '[' or '{') depth++;
            else if (c is ']' or '}') depth--;
            else if (c == ',' && depth == 0) { var p = s[start..i].Trim(); if (p.Length > 0) yield return p; start = i + 1; }
        }
        var last = s[start..].Trim();
        if (last.Length > 0) yield return last;
    }

    private static string Unquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && (s[0] == '"' && s[^1] == '"' || s[0] == '\'' && s[^1] == '\'')) return s[1..^1];
        return s;
    }
}
