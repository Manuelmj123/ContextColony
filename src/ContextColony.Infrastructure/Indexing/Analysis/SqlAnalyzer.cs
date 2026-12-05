using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;
using static ContextColony.Infrastructure.Indexing.Analysis.AnalysisKit;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>
/// SQL files (schemas, migrations, procedures). <c>CREATE TABLE/VIEW/PROCEDURE/FUNCTION</c> become symbols and graph nodes
/// owned by this repository (<see cref="GraphEdgeKind.Contains"/>), so "who owns table X" has an answer; statements inside
/// procedures/views become Reads/Writes edges from the procedure, and loose DML becomes repository-level edges.
/// </summary>
public sealed partial class SqlAnalyzer : ILanguageAnalyzer
{
    public string Name => "sql";
    public bool CanAnalyze(SourceDocument document) => document.Language == "sql";

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var text = document.Content;
        var lex = Lexer.Lex(text, LexStyle.Sql);
        var code = lex.Code;
        var lines = new LineMap(text);

        var creates = CreateRegex().Matches(code).Cast<Match>().ToList();
        var covered = new List<(int Start, int End)>();
        for (var i = 0; i < creates.Count; i++)
        {
            var m = creates[i];
            var kindWord = m.Groups["kind"].Value.ToUpperInvariant();
            var rawName = m.Groups["name"].Value;
            var name = GraphKeys.NormalizeTable(rawName);
            var end = StatementEnd(code, m.Index + m.Length, kindWord is "PROCEDURE" or "PROC" or "FUNCTION" or "TRIGGER", i + 1 < creates.Count ? creates[i + 1].Index : code.Length);
            covered.Add((m.Index, end));
            var startLine = lines.LineOf(m.Index);
            var endLine = lines.LineOf(Math.Max(m.Index, end - 1));
            var body = text[m.Index..Math.Min(end, text.Length)];
            var symbolKind = kindWord switch
            {
                "TABLE" => SymbolKind.Table,
                "VIEW" or "MATERIALIZED VIEW" => SymbolKind.View,
                "PROCEDURE" or "PROC" => SymbolKind.StoredProcedure,
                "FUNCTION" => SymbolKind.Function,
                _ => SymbolKind.Module,
            };
            var meta = new Dictionary<string, string> { ["sqlObject"] = kindWord.ToLowerInvariant() };
            if (symbolKind == SymbolKind.Table)
            {
                var cols = ColumnRegex().Matches(body).Select(c => $"{c.Groups[1].Value.Trim('"', '[', ']', '`')}:{c.Groups[2].Value}")
                    .Where(c => !Regex.IsMatch(c, @"^(CONSTRAINT|PRIMARY|FOREIGN|UNIQUE|CHECK|INDEX|KEY):", RegexOptions.IgnoreCase)).ToList();
                meta["columns"] = Truncate(string.Join(",", cols), 1500);
                foreach (Match fk in ReferencesRegex().Matches(body))
                    result.Facts.Add(new GraphFact(GraphKeys.Table(rawName), GraphNodeKind.Table, name, GraphEdgeKind.References, GraphKeys.Table(fk.Groups[1].Value), GraphNodeKind.Table,
                        GraphKeys.NormalizeTable(fk.Groups[1].Value), 0.9, lines.LineOf(m.Index + fk.Index), Truncate(fk.Value, 200)));
            }
            result.Symbols.Add(new ExtractedSymbol(symbolKind, name, name, startLine, endLine, Cap(body.Trim()),
                Regex.Replace(text[m.Index..(m.Index + m.Length)], @"\s+", " ").Trim(), null, LeadingComment(text, lines, startLine), meta));

            switch (symbolKind)
            {
                case SymbolKind.Table:
                    result.Facts.Add(Table(GraphEdgeKind.Contains, rawName, startLine, $"CREATE TABLE {rawName}", 1.0));
                    break;
                case SymbolKind.View:
                    result.Facts.Add(new GraphFact(null, GraphNodeKind.Repository, null, GraphEdgeKind.Contains, GraphKeys.Table(rawName), GraphNodeKind.Table, name, 1.0, startLine,
                        $"CREATE VIEW {rawName}", new() { ["objectType"] = "view" }));
                    AddBodyReferences(result, GraphKeys.Table(rawName), GraphNodeKind.Table, name, body, startLine);
                    break;
                case SymbolKind.StoredProcedure or SymbolKind.Function:
                    result.Facts.Add(StoredProcedure(rawName, startLine, $"CREATE {kindWord} {rawName}", GraphEdgeKind.Contains, 1.0));
                    AddBodyReferences(result, GraphKeys.StoredProcedure(rawName), GraphNodeKind.StoredProcedure, name, body, startLine);
                    break;
            }
        }

        foreach (Match m in AlterRegex().Matches(code))
            result.Facts.Add(Table(GraphEdgeKind.Contains, m.Groups["name"].Value, lines.LineOf(m.Index), TrimEvidence(text, m.Index), 0.9));

        // loose DML outside of CREATE bodies (seed scripts, migrations)
        var offset = 0;
        foreach (var piece in Regex.Split(code, @"(;|\n\s*GO\s*\n)"))
        {
            var start = offset;
            offset += piece.Length;
            if (piece.Length < 8 || covered.Any(c => start >= c.Start && start < c.End)) continue;
            var original = text.Substring(start, piece.Length);
            if (!LooksLikeSql(original)) continue;
            var line = lines.LineOf(start + (piece.Length - piece.TrimStart().Length));
            AddSqlFacts(result, original, line);
        }

        var dialect = DetectDialect(code);
        if (dialect != null) AddUnique(result.ProfileHints.Databases, dialect);
        return result;
    }

    private static void AddBodyReferences(AnalysisResult result, string sourceKey, GraphNodeKind sourceKind, string sourceName, string body, int line)
    {
        var refs = ExtractSql(body);
        foreach (var r in refs)
        {
            if (GraphKeys.NormalizeTable(r.Name) == sourceName) continue;
            var targetKind = r.Kind == GraphEdgeKind.Calls ? GraphNodeKind.StoredProcedure : GraphNodeKind.Table;
            var key = r.Kind == GraphEdgeKind.Calls ? GraphKeys.StoredProcedure(r.Name) : GraphKeys.Table(r.Name);
            result.Facts.Add(new GraphFact(sourceKey, sourceKind, sourceName, r.Kind, key, targetKind, GraphKeys.NormalizeTable(r.Name), 0.9,
                line + body[..Math.Min(r.Offset, body.Length)].Count(c => c == '\n'), $"{sourceName} {r.Kind.ToString().ToLowerInvariant()} {r.Name}"));
        }
    }

    private static int StatementEnd(string code, int from, bool isRoutine, int nextCreate)
    {
        if (isRoutine)
        {
            // routines contain ';' — end at GO / $$ terminator / next CREATE
            var go = Regex.Match(code[from..nextCreate], @"\n\s*GO\s*(\n|$)|\$\$\s*;|\$\$\s*LANGUAGE[^;]*;|\bEND\s*;\s*(\n\s*\n|$)", RegexOptions.IgnoreCase);
            return go.Success ? from + go.Index + go.Length : nextCreate;
        }
        var depth = 0;
        for (var i = from; i < nextCreate; i++)
        {
            if (code[i] == '(') depth++;
            else if (code[i] == ')') depth--;
            else if (code[i] == ';' && depth <= 0) return i + 1;
        }
        return nextCreate;
    }

    private static string? LeadingComment(string text, LineMap lines, int startLine)
    {
        var doc = new List<string>();
        for (var l = startLine - 1; l >= 1; l--)
        {
            var s = lines.Slice(text, l, l).Trim();
            if (!s.StartsWith("--", StringComparison.Ordinal)) break;
            doc.Insert(0, s.TrimStart('-').Trim());
        }
        return doc.Count == 0 ? null : Truncate(string.Join("\n", doc), 1000);
    }

    private static string? DetectDialect(string code)
    {
        if (Regex.IsMatch(code, @"\bSERIAL\b|\bBIGSERIAL\b|\bJSONB\b|\$\$|\bplpgsql\b|\bTIMESTAMPTZ\b", RegexOptions.IgnoreCase)) return "PostgreSQL";
        if (Regex.IsMatch(code, @"\bNVARCHAR\b|\bIDENTITY\s*\(|\bGO\b|\bdbo\.|\[\w+\]\.\[", RegexOptions.IgnoreCase)) return "SQL Server";
        if (Regex.IsMatch(code, @"\bAUTO_INCREMENT\b|\bENGINE\s*=", RegexOptions.IgnoreCase)) return "MySQL";
        if (Regex.IsMatch(code, @"\bVARCHAR2\b|\bNUMBER\s*\(", RegexOptions.IgnoreCase)) return "Oracle";
        if (Regex.IsMatch(code, @"\bAUTOINCREMENT\b", RegexOptions.IgnoreCase)) return "SQLite";
        return null;
    }

    private const string Ident = @"(?<name>(?:[\[""`]?[\w$]+[\]""`]?\.){0,2}[\[""`]?[\w$]+[\]""`]?)";
    [GeneratedRegex(@"\bCREATE\s+(?:OR\s+(?:REPLACE|ALTER)\s+)?(?:TEMP(?:ORARY)?\s+|UNLOGGED\s+|GLOBAL\s+)?(?<kind>TABLE|MATERIALIZED\s+VIEW|VIEW|PROCEDURE|PROC|FUNCTION|TRIGGER)\s+(?:IF\s+NOT\s+EXISTS\s+)?" + Ident, RegexOptions.IgnoreCase)]
    private static partial Regex CreateRegex();
    [GeneratedRegex(@"\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?" + Ident, RegexOptions.IgnoreCase)]
    private static partial Regex AlterRegex();
    [GeneratedRegex(@"(?m)^\s*([\[""`]?[A-Za-z_]\w*[\]""`]?)\s+([A-Za-z]+(?:\s*\([^)]*\))?)")]
    private static partial Regex ColumnRegex();
    [GeneratedRegex(@"\bREFERENCES\s+((?:[\[""`]?[\w$]+[\]""`]?\.)?[\[""`]?[\w$]+[\]""`]?)", RegexOptions.IgnoreCase)]
    private static partial Regex ReferencesRegex();
}
