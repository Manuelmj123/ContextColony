using System.Text;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>Lexical conventions of a language family, enough to find comments and string literals.</summary>
public sealed record LexStyle(
    string[] LineComments,
    string? BlockOpen,
    string? BlockClose,
    char[] Quotes,
    bool TripleQuotes = false,
    bool JsTemplates = false,
    bool BacktickRaw = false)
{
    public static readonly LexStyle CLike = new(["//"], "/*", "*/", ['"', '\'']);
    public static readonly LexStyle JavaScript = new(["//"], "/*", "*/", ['"', '\'', '`'], JsTemplates: true);
    public static readonly LexStyle Go = new(["//"], "/*", "*/", ['"', '\'', '`'], BacktickRaw: true);
    public static readonly LexStyle Jvm = new(["//"], "/*", "*/", ['"', '\''], TripleQuotes: true);
    public static readonly LexStyle Python = new(["#"], null, null, ['"', '\''], TripleQuotes: true);
    public static readonly LexStyle Sql = new(["--"], "/*", "*/", ['\'']);
    public static readonly LexStyle Hash = new(["#"], null, null, ['"', '\'']);
}

/// <summary>A string literal: <see cref="Start"/> is the offset of the opening quote; <see cref="Value"/> is the raw text between the quotes.</summary>
public sealed record StringToken(int Start, int End, string Value, char Quote, bool Triple);

public sealed class LexResult
{
    /// <summary>The source with comments and string contents replaced by spaces (newlines and quotes kept), same length as the input.
    /// Regexes and brace matching run on this so that braces inside strings/comments can never confuse them.</summary>
    public required string Code { get; init; }
    public required string Text { get; init; }
    public required List<StringToken> Strings { get; init; }
    private Dictionary<int, StringToken>? _byStart;

    /// <summary>The string literal whose opening quote is at <paramref name="offset"/> (whitespace before it is skipped).</summary>
    public StringToken? StringAt(int offset)
    {
        _byStart ??= Strings.ToDictionary(s => s.Start);
        while (offset < Code.Length && char.IsWhiteSpace(Code[offset])) offset++;
        // tolerate a one-letter string prefix such as Python f"..." / r"..." / b"..." or C# @"..." / $"..."
        if (_byStart.TryGetValue(offset, out var t)) return t;
        if (offset + 1 < Code.Length && (char.IsLetter(Code[offset]) || Code[offset] is '@' or '$') && _byStart.TryGetValue(offset + 1, out t)) return t;
        if (offset + 2 < Code.Length && char.IsLetter(Code[offset]) && char.IsLetter(Code[offset + 1]) && _byStart.TryGetValue(offset + 2, out t)) return t;
        return null;
    }

    /// <summary>Offset of the bracket closing the one at <paramref name="open"/>, or -1.</summary>
    public int MatchClose(int open)
    {
        if (open < 0 || open >= Code.Length) return -1;
        var o = Code[open];
        var c = o switch { '{' => '}', '(' => ')', '[' => ']', _ => '\0' };
        if (c == '\0') return -1;
        var depth = 0;
        for (var i = open; i < Code.Length; i++)
        {
            if (Code[i] == o) depth++;
            else if (Code[i] == c && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>First occurrence of <paramref name="ch"/> at or after <paramref name="from"/> (in blanked code).</summary>
    public int IndexOf(char ch, int from, int limit = int.MaxValue)
    {
        var end = Math.Min(Code.Length, limit);
        for (var i = Math.Max(0, from); i < end; i++) if (Code[i] == ch) return i;
        return -1;
    }
}

/// <summary>
/// Tiny language-agnostic lexer. Regex-based analyzers are only reliable if they never look inside comments or
/// string literals, so every non-Roslyn analyzer first runs this pass: it is linear, allocation-light and never throws.
/// </summary>
public static class Lexer
{
    public static LexResult Lex(string text, LexStyle style)
    {
        var code = new StringBuilder(text);
        var strings = new List<StringToken>();
        var i = 0;
        var n = text.Length;
        while (i < n)
        {
            var ch = text[i];
            // line comments
            var lc = MatchAny(text, i, style.LineComments);
            if (lc != null)
            {
                var end = text.IndexOf('\n', i);
                if (end < 0) end = n;
                Blank(code, i, end);
                i = end;
                continue;
            }
            if (style.BlockOpen != null && string.CompareOrdinal(text, i, style.BlockOpen, 0, style.BlockOpen.Length) == 0)
            {
                var end = text.IndexOf(style.BlockClose!, i + style.BlockOpen.Length, StringComparison.Ordinal);
                end = end < 0 ? n : end + style.BlockClose!.Length;
                Blank(code, i, end);
                i = end;
                continue;
            }
            if (Array.IndexOf(style.Quotes, ch) >= 0)
            {
                // triple-quoted (python """/''' , java/kotlin text blocks """)
                if (style.TripleQuotes && i + 2 < n && text[i + 1] == ch && text[i + 2] == ch)
                {
                    var close = text.IndexOf(new string(ch, 3), i + 3, StringComparison.Ordinal);
                    var endq = close < 0 ? n : close;
                    strings.Add(new StringToken(i, Math.Min(n, endq + 3), text[(i + 3)..endq], ch, true));
                    Blank(code, i + 3, endq);
                    i = close < 0 ? n : close + 3;
                    continue;
                }
                if (ch == '`' && style.JsTemplates)
                {
                    var j = i + 1;
                    var depth = 0;
                    while (j < n)
                    {
                        if (text[j] == '\\') { j += 2; continue; }
                        if (depth == 0 && text[j] == '`') break;
                        if (text[j] == '$' && j + 1 < n && text[j + 1] == '{') { depth++; j += 2; continue; }
                        if (depth > 0 && text[j] == '{') depth++;
                        else if (depth > 0 && text[j] == '}') depth--;
                        j++;
                    }
                    var endq = Math.Min(j, n);
                    strings.Add(new StringToken(i, Math.Min(n, endq + 1), text[(i + 1)..endq], ch, false));
                    Blank(code, i + 1, endq);
                    i = endq + 1;
                    continue;
                }
                if (ch == '`' && style.BacktickRaw)
                {
                    var close = text.IndexOf('`', i + 1);
                    var endq = close < 0 ? n : close;
                    strings.Add(new StringToken(i, Math.Min(n, endq + 1), text[(i + 1)..endq], ch, false));
                    Blank(code, i + 1, endq);
                    i = endq + 1;
                    continue;
                }
                {
                    var j = i + 1;
                    while (j < n && text[j] != ch && text[j] != '\n')
                    {
                        if (text[j] == '\\') j++;
                        j++;
                    }
                    var endq = Math.Min(j, n);
                    strings.Add(new StringToken(i, Math.Min(n, endq + 1), text[(i + 1)..endq], ch, false));
                    Blank(code, i + 1, endq);
                    i = endq + 1;
                    continue;
                }
            }
            i++;
        }
        return new LexResult { Code = code.ToString(), Text = text, Strings = strings };
    }

    private static string? MatchAny(string text, int i, string[] tokens)
    {
        foreach (var t in tokens)
            if (string.CompareOrdinal(text, i, t, 0, t.Length) == 0) return t;
        return null;
    }

    private static void Blank(StringBuilder sb, int from, int to)
    {
        for (var k = from; k < to && k < sb.Length; k++)
            if (sb[k] != '\n' && sb[k] != '\r') sb[k] = ' ';
    }
}
