using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;
using static ContextColony.Infrastructure.Indexing.Analysis.AnalysisKit;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>
/// Markdown docs. Documentation is where the "why" lives, so it is indexed as first-class Section symbols:
/// long docs are split on headings (each chunk keeps its heading path for context), the root README feeds the
/// repository profile (summary/purpose), and ADRs are emitted whole with <c>adr=true</c> metadata so the knowledge
/// pipeline can turn them into Decision entries.
/// </summary>
public sealed partial class MarkdownAnalyzer : ILanguageAnalyzer
{
    public string Name => "markdown";
    public bool CanAnalyze(SourceDocument document) => document.Language == "markdown";

    private const int SplitThresholdLines = 60;

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var text = document.Content;
        var lines = new LineMap(text);
        var headings = Headings(text, lines);
        var title = headings.FirstOrDefault(h => h.Level == 1)?.Title ?? headings.FirstOrDefault()?.Title ?? FileStem(document.Path);
        var path = document.Path;

        if (IsAdr(path, text, headings))
        {
            var meta = new Dictionary<string, string> { ["adr"] = "true", ["title"] = title };
            var status = SectionText(text, lines, headings, "status");
            if (status is null)
            {
                var sm = Regex.Match(text, @"(?im)^\s*\**status\**\s*[:\-]\s*\**([A-Za-z ]+)");
                if (sm.Success) status = sm.Groups[1].Value;
            }
            if (status != null) meta["status"] = Truncate(FirstLine(status), 60);
            var date = Regex.Match(text, @"\b(\d{4}-\d{2}-\d{2})\b");
            if (date.Success) meta["date"] = date.Groups[1].Value;
            var number = Regex.Match(FileName(path), @"^(\d{3,5})");
            if (number.Success) meta["number"] = number.Groups[1].Value;
            foreach (var section in new[] { "context", "decision", "consequences" })
                if (SectionText(text, lines, headings, section) is { } st) meta[section] = Truncate(st, 1500);
            result.Symbols.Add(new ExtractedSymbol(SymbolKind.Section, title, $"{path}#{Slug(title)}", 1, lines.LineCount, Cap(text), $"ADR: {title}", null, null, meta));
            return result;
        }

        if (IsRootReadme(path)) ReadmeProfile(result, text);

        if (lines.LineCount <= SplitThresholdLines || headings.Count <= 1)
        {
            result.Symbols.Add(new ExtractedSymbol(SymbolKind.Section, title, $"{path}#{Slug(title)}", 1, lines.LineCount, Cap(text), title, null, null,
                new() { ["doc"] = DocKind(path) }));
            return result;
        }

        // split on headings (levels 1-3); content before the first heading goes with the title
        var splits = headings.Where(h => h.Level <= 3).ToList();
        var stack = new List<(int Level, string Title)>();
        for (var i = 0; i < splits.Count; i++)
        {
            var h = splits[i];
            var start = i == 0 ? 1 : h.Line;
            var end = i + 1 < splits.Count ? splits[i + 1].Line - 1 : lines.LineCount;
            while (stack.Count > 0 && stack[^1].Level >= h.Level) stack.RemoveAt(stack.Count - 1);
            stack.Add((h.Level, h.Title));
            var content = lines.Slice(text, start, end).Trim();
            if (content.Length < 20) continue;
            var headingPath = string.Join(" > ", stack.Select(s => s.Title));
            result.Symbols.Add(new ExtractedSymbol(SymbolKind.Section, h.Title, $"{path}#{Slug(h.Title)}", start, Math.Max(start, end), Cap(content), headingPath,
                stack.Count > 1 ? stack[^2].Title : null, null, new() { ["doc"] = DocKind(path), ["headingPath"] = headingPath }));
        }
        return result;
    }

    public sealed record Heading(int Level, string Title, int Line);

    private static List<Heading> Headings(string text, LineMap lines)
    {
        var list = new List<Heading>();
        var inFence = false;
        foreach (Match m in Regex.Matches(text, @"(?m)^(```|~~~)|^(#{1,6})[ \t]+(.+?)[ \t#]*\r?$"))
        {
            if (m.Groups[1].Success) { inFence = !inFence; continue; }
            if (inFence) continue;
            list.Add(new Heading(m.Groups[2].Value.Length, m.Groups[3].Value.Trim(), lines.LineOf(m.Index)));
        }
        return list;
    }

    private static string? SectionText(string text, LineMap lines, List<Heading> headings, string name)
    {
        var idx = headings.FindIndex(h => h.Title.Trim('*', ' ', ':').Equals(name, StringComparison.OrdinalIgnoreCase)
                                          || h.Title.StartsWith(name, StringComparison.OrdinalIgnoreCase) && h.Title.Length < name.Length + 20);
        if (idx < 0) return null;
        var h = headings[idx];
        var next = headings.Skip(idx + 1).FirstOrDefault(x => x.Level <= h.Level);
        var end = next is null ? lines.LineCount : next.Line - 1;
        if (end <= h.Line) return null;
        var body = lines.Slice(text, h.Line + 1, end).Trim();
        return body.Length == 0 ? null : body;
    }

    public static bool IsAdr(string path, string text, List<Heading> headings)
    {
        var p = path.ToLowerInvariant();
        if (Regex.IsMatch(p, @"(^|/)(adr|adrs|decisions|architecture[-_]decisions|decision-records)/") && !p.EndsWith("readme.md") && !p.EndsWith("template.md")) return true;
        var titles = headings.Select(h => h.Title.ToLowerInvariant().Trim('*', ':', ' ')).ToHashSet();
        var hasAdrHeadings = titles.Contains("decision") && (titles.Contains("status") || titles.Contains("context") || Regex.IsMatch(text, @"(?im)^\s*\**status\**\s*:"));
        return hasAdrHeadings && (Regex.IsMatch(AnalysisKit.FileName(p), @"^\d{3,5}[-_]") || titles.Contains("context"));
    }

    private static bool IsRootReadme(string path) => Regex.IsMatch(path, @"^readme(\.[a-z]+)?\.md$", RegexOptions.IgnoreCase);

    private static string DocKind(string path)
    {
        var f = FileName(path).ToLowerInvariant();
        if (f.StartsWith("readme")) return "readme";
        if (f.StartsWith("changelog") || f.StartsWith("history")) return "changelog";
        if (f.StartsWith("contributing")) return "contributing";
        if (f.Contains("runbook") || path.Contains("runbook", StringComparison.OrdinalIgnoreCase)) return "runbook";
        return "doc";
    }

    /// <summary>First meaningful paragraph (no badges/HTML/headings/code) → summary; a "Purpose/Overview/About" section or first sentence → purpose.</summary>
    private static void ReadmeProfile(AnalysisResult result, string text)
    {
        var paragraphs = new List<string>();
        var current = new List<string>();
        var inFence = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal) || line.TrimStart().StartsWith("~~~", StringComparison.Ordinal)) { inFence = !inFence; Flush(); continue; }
            if (inFence) continue;
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith('#') || t.StartsWith('<') || t.StartsWith("[![") || t.StartsWith("![") || t.StartsWith('|') || t.StartsWith("---") || t.StartsWith("==="))
            { Flush(); continue; }
            current.Add(t);
        }
        Flush();

        var meaningful = paragraphs.Where(p => p.Length >= 30 && !p.StartsWith("- ") && !p.StartsWith("* ")).ToList();
        if (meaningful.Count > 0)
        {
            result.ProfileHints.Summary = Truncate(meaningful[0], 600);
            foreach (var p in meaningful.Take(3)) result.ProfileHints.Readme.Add(Truncate(p, 300));
        }
        var headings = Headings(text, new LineMap(text));
        var purpose = SectionText(text, new LineMap(text), headings, "purpose") ?? SectionText(text, new LineMap(text), headings, "overview") ?? SectionText(text, new LineMap(text), headings, "about");
        if (purpose != null) result.ProfileHints.Purpose = Truncate(StripMarkdown(purpose.Split("\n\n")[0]), 400);
        else if (result.ProfileHints.Summary is { } s)
        {
            var sentence = Regex.Match(s, @"^.+?[.!?](\s|$)");
            result.ProfileHints.Purpose = Truncate(sentence.Success ? sentence.Value.Trim() : s, 300);
        }
        if (result.ProfileHints.Summary != null) result.ProfileHints.Summary = StripMarkdown(result.ProfileHints.Summary);

        void Flush()
        {
            if (current.Count > 0) paragraphs.Add(string.Join(" ", current));
            current.Clear();
        }
    }

    private static string StripMarkdown(string s)
    {
        s = Regex.Replace(s, @"\[([^\]]+)\]\([^)]+\)", "$1");
        s = Regex.Replace(s, @"[*_`]{1,3}([^*_`]+)[*_`]{1,3}", "$1");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    private static string FirstLine(string s) => StripMarkdown(s.Split('\n')[0]).Trim('*', ' ');

    private static string Slug(string title) => Regex.Replace(title.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
}

/// <summary>
/// Fallback for files no specific analyzer understood (shell, Ruby, Rust, PHP, config…): a Module symbol per file,
/// or per ~120-line chunk split on blank lines, so every indexed file is still searchable.
/// </summary>
public sealed class GenericAnalyzer : ILanguageAnalyzer
{
    public string Name => "generic";
    public bool CanAnalyze(SourceDocument document) => true;

    private const int ChunkLines = 120;

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var text = document.Content;
        if (string.IsNullOrWhiteSpace(text)) return result;
        var lines = text.Split('\n');
        var name = FileName(document.Path);
        if (lines.Length <= ChunkLines * 3 / 2)
        {
            result.Symbols.Add(new ExtractedSymbol(SymbolKind.Module, name, document.Path, 1, lines.Length, Cap(text), name, null, null, new() { ["language"] = document.Language }));
            return result;
        }
        var start = 0;
        var part = 1;
        while (start < lines.Length)
        {
            var end = Math.Min(lines.Length, start + ChunkLines);
            if (end < lines.Length)
            {
                // prefer to cut at a blank line within the last third of the chunk
                for (var k = end; k > start + ChunkLines * 2 / 3; k--)
                    if (string.IsNullOrWhiteSpace(lines[k - 1])) { end = k; break; }
            }
            var chunk = string.Join('\n', lines[start..end]);
            if (chunk.Trim().Length > 0)
                result.Symbols.Add(new ExtractedSymbol(SymbolKind.Module, $"{name} (part {part})", $"{document.Path}#{part}", start + 1, end, Cap(chunk), $"{name} lines {start + 1}-{end}",
                    null, null, new() { ["language"] = document.Language, ["part"] = part.ToString() }));
            part++;
            start = end;
        }
        return result;
    }
}
