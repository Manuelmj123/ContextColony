using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;
using static ContextColony.Infrastructure.Indexing.Analysis.AnalysisKit;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>
/// Go analyzer: funcs/methods/structs/interfaces; routes for net/http (incl. Go 1.22 "GET /x" patterns), gin, echo,
/// chi (with <c>Route</c> sub-routers), gorilla/mux and fiber; http client calls; NATS/Kafka/AMQP messaging; SQL literals.
/// </summary>
public sealed partial class GoAnalyzer : ILanguageAnalyzer
{
    public string Name => "go";
    public bool CanAnalyze(SourceDocument document) => document.Language == "go";

    private static readonly (string Module, string Framework)[] ImportFrameworks =
    [
        ("github.com/gin-gonic/gin", "Gin"), ("github.com/labstack/echo", "Echo"), ("github.com/go-chi/chi", "chi"), ("github.com/gorilla/mux", "gorilla/mux"),
        ("github.com/gofiber/fiber", "Fiber"), ("net/http", "net/http"), ("github.com/segmentio/kafka-go", "Kafka"), ("github.com/confluentinc/confluent-kafka-go", "Kafka"),
        ("github.com/IBM/sarama", "Kafka"), ("github.com/Shopify/sarama", "Kafka"), ("github.com/rabbitmq/amqp091-go", "RabbitMQ"), ("github.com/streadway/amqp", "RabbitMQ"),
        ("github.com/nats-io/nats.go", "NATS"), ("gorm.io/gorm", "GORM"), ("github.com/jackc/pgx", "PostgreSQL"), ("github.com/lib/pq", "PostgreSQL"),
        ("database/sql", "database/sql"), ("github.com/jmoiron/sqlx", "sqlx"), ("go.mongodb.org/mongo-driver", "MongoDB"), ("github.com/redis/go-redis", "Redis"),
        ("github.com/go-redis/redis", "Redis"), ("google.golang.org/grpc", "gRPC"), ("github.com/spf13/cobra", "Cobra CLI"),
    ];

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var text = document.Content;
        var lex = Lexer.Lex(text, LexStyle.Go);
        var lines = new LineMap(text);
        var code = lex.Code;
        var pkg = PackageRegex().Match(code) is { Success: true } pm ? pm.Groups[1].Value : FileStem(document.Path);

        // ---- declarations
        foreach (Match m in FuncRegex().Matches(code))
        {
            var name = m.Groups["name"].Value;
            var recvType = m.Groups["recv"].Success ? m.Groups["recv"].Value : null;
            var paramOpen = m.Index + m.Length - 1;
            var paramClose = lex.MatchClose(paramOpen);
            if (paramClose < 0) continue;
            var bodyOpen = FindBodyOpen(code, paramClose);
            var close = bodyOpen < 0 ? paramClose : lex.MatchClose(bodyOpen);
            if (close < 0) close = paramClose;
            var sig = Regex.Replace(text[m.Index..(bodyOpen < 0 ? paramClose + 1 : bodyOpen)], @"\s+", " ").Trim();
            var startLine = lines.LineOf(m.Index);
            var endLine = lines.LineOf(close);
            result.Symbols.Add(new ExtractedSymbol(recvType is null ? SymbolKind.Function : SymbolKind.Method, name, recvType is null ? $"{pkg}.{name}" : $"{pkg}.{recvType}.{name}",
                startLine, endLine, Cap(lines.Slice(text, startLine, endLine)), Truncate(sig, 400), recvType is null ? pkg : $"{pkg}.{recvType}", GoDoc(text, lines, startLine)));
        }
        foreach (Match m in TypeRegex().Matches(code))
        {
            var name = m.Groups["name"].Value;
            var kindWord = m.Groups["kind"].Value;
            var open = code.IndexOf('{', m.Index + m.Length - 1);
            var close = lex.MatchClose(open);
            if (close < 0) continue;
            var startLine = lines.LineOf(m.Index);
            var endLine = lines.LineOf(close);
            var body = text[(open + 1)..close];
            var meta = kindWord == "struct"
                ? new Dictionary<string, string> { ["properties"] = Truncate(string.Join(",", Regex.Matches(body, @"(?m)^\s*([A-Z]\w*)\s+([^\s`]+)").Select(f => $"{f.Groups[1].Value}:{f.Groups[2].Value}")), 1500) }
                : null;
            result.Symbols.Add(new ExtractedSymbol(kindWord == "struct" ? SymbolKind.Struct : SymbolKind.Interface, name, $"{pkg}.{name}", startLine, endLine,
                Cap(lines.Slice(text, startLine, endLine)), $"type {name} {kindWord}", pkg, GoDoc(text, lines, startLine), meta));
        }

        Routes(result, lex, lines);
        HttpCalls(result, lex, lines);
        Messaging(result, lex, lines);
        ScanStringLiterals(result, lex, lines, document.Path);

        foreach (var s in lex.Strings.Where(s => s.Quote == '"'))
            foreach (var (mod, fw) in ImportFrameworks)
                if (s.Value == mod || s.Value.StartsWith(mod + "/", StringComparison.Ordinal))
                {
                    if (IsImport(code, s.Start)) AddUnique(result.ProfileHints.Frameworks, fw);
                }
        if (pkg == "main" && Regex.IsMatch(code, @"(?m)^func\s+main\s*\(")) AddUnique(result.ProfileHints.EntryPoints, document.Path);
        return result;
    }

    private static bool IsImport(string code, int offset)
    {
        var before = code[Math.Max(0, offset - 400)..offset];
        return Regex.IsMatch(before, @"import\s*(\(\s*[^)]*)?$|import\s+\w*\s*$");
    }

    private static int FindBodyOpen(string code, int from)
    {
        // the body brace is the first '{' after the result list that ends its line
        for (var i = from + 1; i < code.Length; i++)
        {
            if (code[i] == '\n' && code[from..i].Trim().Length > 0 && !code[from..i].Contains('{') && !code[from..i].TrimEnd().EndsWith(',')) return -1;
            if (code[i] != '{') continue;
            var rest = code[(i + 1)..Math.Min(code.Length, i + 200)];
            var nl = rest.IndexOf('\n');
            var tail = (nl < 0 ? rest : rest[..nl]).Trim();
            if (tail.Length == 0 || !tail.StartsWith('}')) return i; // `interface{}` / `struct{}` in result types close immediately
        }
        return -1;
    }

    private static string? GoDoc(string text, LineMap lines, int startLine)
    {
        var doc = new List<string>();
        for (var l = startLine - 1; l >= 1; l--)
        {
            var s = lines.Slice(text, l, l).Trim();
            if (!s.StartsWith("//", StringComparison.Ordinal)) break;
            doc.Insert(0, s[2..].Trim());
        }
        return doc.Count == 0 ? null : Truncate(string.Join("\n", doc), 2000);
    }

    // ------------------------------------------------------------------ routes

    private static void Routes(AnalysisResult result, LexResult lex, LineMap lines)
    {
        var code = lex.Code;
        var groups = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in GroupRegex().Matches(code))
        {
            var s = lex.StringAt(m.Index + m.Length);
            if (s is null) continue;
            groups[m.Groups["var"].Value] = CombineRoute(groups.GetValueOrDefault(m.Groups["parent"].Value, ""), s.Value).TrimEnd('/');
        }
        // chi r.Route("/api", func(r chi.Router) { ... }) → offset ranges with a prefix
        var ranges = new List<(int Start, int End, string Prefix)>();
        foreach (Match m in ChiRouteRegex().Matches(code))
        {
            var s = lex.StringAt(m.Index + m.Length);
            if (s is null) continue;
            var open = lex.IndexOf('{', s.End);
            var close = lex.MatchClose(open);
            if (close < 0) continue;
            ranges.Add((open, close, s.Value));
        }
        string PrefixAt(int offset, string recv)
        {
            var p = string.Join("", ranges.Where(r => r.Start < offset && offset < r.End).OrderBy(r => r.Start).Select(r => "/" + r.Prefix.Trim('/')));
            return CombineRoute(p, groups.GetValueOrDefault(recv, "")).TrimEnd('/');
        }

        foreach (Match m in HandleFuncRegex().Matches(code))
        {
            var s = lex.StringAt(m.Index + m.Length);
            if (s is null) continue;
            var pattern = s.Value.Trim();
            var verb = "ANY";
            var sp = pattern.IndexOf(' ');
            if (sp > 0 && Regex.IsMatch(pattern[..sp], "^[A-Z]+$")) { verb = pattern[..sp]; pattern = pattern[(sp + 1)..].Trim(); }
            var close = lex.MatchClose(m.Index + m.Length - 1);
            if (close > 0)
            {
                var methods = Regex.Match(code[close..Math.Min(code.Length, close + 80)], @"^\)\s*\.Methods\(\s*");
                if (methods.Success && lex.StringAt(close + methods.Length) is { } ms) verb = ms.Value.ToUpperInvariant();
            }
            if (!pattern.StartsWith('/')) continue;
            var handler = HandlerName(code, s.End);
            AddEndpoint(result, lex, lines, verb, CombineRoute(PrefixAt(m.Index, m.Groups["recv"].Value), pattern), handler, m.Index, "net/http");
        }
        foreach (Match m in VerbRouteRegex().Matches(code))
        {
            var recv = m.Groups["recv"].Value;
            if (recv is "http" or "client" or "httpClient" or "c" or "ctx") continue;
            var s = lex.StringAt(m.Index + m.Length);
            if (s is null || !s.Value.StartsWith('/')) continue;
            // a route registration has a handler argument; an http client call (client.Get(url)) does not
            var after = code[s.End..Math.Min(code.Length, s.End + 20)].TrimStart();
            if (!after.StartsWith(',')) continue;
            var verb = m.Groups["verb"].Value.ToUpperInvariant();
            if (verb is "ANY" or "ALL" or "HANDLE") verb = "ANY";
            var framework = char.IsUpper(m.Groups["verb"].Value[1]) ? "gin/echo" : "chi/fiber";
            AddEndpoint(result, lex, lines, verb, CombineRoute(PrefixAt(m.Index, recv), s.Value), HandlerName(code, s.End), m.Index, framework);
        }
    }

    private static string HandlerName(string code, int from)
    {
        var m = Regex.Match(code[from..Math.Min(code.Length, from + 200)], @"^\s*,\s*([\w.]+)");
        return m.Success && m.Groups[1].Value != "func" ? m.Groups[1].Value : "func";
    }

    private static void AddEndpoint(AnalysisResult result, LexResult lex, LineMap lines, string verb, string route, string handler, int offset, string framework)
    {
        var line = lines.LineOf(offset);
        var display = $"{verb} {route}";
        var meta = new Dictionary<string, string> { ["method"] = verb, ["route"] = route, ["handler"] = handler, ["framework"] = framework, ["requestTypes"] = "", ["responseTypes"] = "" };
        result.Symbols.Add(new ExtractedSymbol(SymbolKind.Endpoint, display, $"{verb} {GraphKeys.NormalizeRoute(route)}", line, line, lines.Slice(lex.Text, line, line).Trim(),
            $"{display} → {handler}", null, null, meta));
        result.Facts.Add(Exposes(verb, route, line, TrimEvidence(lex.Text, offset), new() { ["handler"] = handler }));
    }

    // ------------------------------------------------------------------ http client

    private static void HttpCalls(AnalysisResult result, LexResult lex, LineMap lines)
    {
        var code = lex.Code;
        foreach (Match m in ClientCallRegex().Matches(code))
        {
            var verb = m.Groups["verb"].Value.ToUpperInvariant();
            var argStart = m.Index + m.Length;
            if (m.Groups["newreq"].Success)
            {
                var vm = Regex.Match(code[argStart..Math.Min(code.Length, argStart + 120)], @"^\s*(?:\w+\s*,\s*)?(?:http\.Method(\w+)|(?=""))");
                if (!vm.Success) continue;
                if (vm.Groups[1].Success) { verb = vm.Groups[1].Value.ToUpperInvariant(); argStart += vm.Length; }
                else
                {
                    var vs = lex.StringAt(argStart + vm.Length);
                    if (vs is null) continue;
                    verb = vs.Value.ToUpperInvariant();
                    argStart = vs.End;
                }
                var comma = code.IndexOf(',', argStart);
                if (comma < 0) continue;
                argStart = comma + 1;
            }
            else if (verb == "POSTFORM") verb = "POST";
            var raw = RouteArg(lex, argStart);
            if (raw is null || CleanConsumerRoute(raw) is not { } route) continue;
            var line = lines.LineOf(m.Index);
            var evidence = TrimEvidence(lex.Text, m.Index);
            var meta = new Dictionary<string, string> { ["client"] = "net/http" };
            if (HostOf(route) is { } host)
            {
                var cls = ClassifyHost(host);
                if (cls == HostClass.External) { AddUrlFacts(result, route, line, evidence, false); continue; }
                if (cls == HostClass.InternalService) { meta["service"] = ServiceNameOf(host); result.Facts.Add(Service(ServiceNameOf(host), line, evidence)); }
            }
            result.Facts.Add(Consumes(verb, route, line, evidence, meta));
        }
    }

    private static string? RouteArg(LexResult lex, int offset)
    {
        var s = lex.StringAt(offset);
        if (s != null) return s.Value;
        var m = ConcatRegex().Match(lex.Code, offset);
        if (m.Success && m.Index == offset && lex.StringAt(m.Index + m.Length) is { } t) return "{base}" + (t.Value.StartsWith('/') ? t.Value : "/" + t.Value);
        m = SprintfRegex().Match(lex.Code, offset);
        if (m.Success && m.Index == offset && lex.StringAt(m.Index + m.Length) is { } f) return f.Value;
        return null;
    }

    // ------------------------------------------------------------------ messaging

    private static void Messaging(AnalysisResult result, LexResult lex, LineMap lines)
    {
        var code = lex.Code;
        foreach (Match m in TopicFieldRegex().Matches(code))
        {
            var s = lex.StringAt(m.Index + m.Length);
            if (s is null || s.Value.Length == 0) continue;
            var before = code[Math.Max(0, m.Index - 300)..m.Index];
            var publish = before.LastIndexOf("Writer", StringComparison.Ordinal) > before.LastIndexOf("Reader", StringComparison.Ordinal)
                          || before.Contains("Produce", StringComparison.Ordinal) || before.Contains("Message{", StringComparison.Ordinal);
            result.Facts.Add(Topic(publish, s.Value, lines.LineOf(m.Index), TrimEvidence(lex.Text, m.Index)));
        }
        foreach (Match m in PubSubRegex().Matches(code))
        {
            var s = lex.StringAt(m.Index + m.Length);
            if (s is null || s.Value.Length == 0 || s.Value.Contains(' ') || s.Value.StartsWith('/')) continue;
            var op = m.Groups["op"].Value;
            var publish = op is "Publish" or "PublishMsg" or "PublishWithContext" or "Produce" or "Request";
            result.Facts.Add(Topic(publish, s.Value, lines.LineOf(m.Index), TrimEvidence(lex.Text, m.Index), 0.8));
        }
    }

    [GeneratedRegex(@"(?m)^package\s+(\w+)")]
    private static partial Regex PackageRegex();
    [GeneratedRegex(@"(?m)^func\s+(?:\(\s*\w*\s*\*?(?<recv>\w+)(?:\[[^\]]*\])?\s*\)\s*)?(?<name>\w+)\s*(?:\[[^\]]*\])?\(")]
    private static partial Regex FuncRegex();
    [GeneratedRegex(@"(?m)^(?:type\s+|\t)(?<name>[A-Za-z_]\w*)(?:\[[^\]]*\])?\s+(?<kind>struct|interface)\s*\{")]
    private static partial Regex TypeRegex();
    [GeneratedRegex(@"(?<var>\w+)\s*:?=\s*(?<parent>\w+)\.Group\(\s*")]
    private static partial Regex GroupRegex();
    [GeneratedRegex(@"\b\w+\.Route\(\s*(?="")")]
    private static partial Regex ChiRouteRegex();
    [GeneratedRegex(@"\b(?<recv>\w+)\.(?:HandleFunc|Handle)\(\s*")]
    private static partial Regex HandleFuncRegex();
    [GeneratedRegex(@"\b(?<recv>\w+)\.(?<verb>GET|POST|PUT|DELETE|PATCH|HEAD|OPTIONS|Any|Get|Post|Put|Delete|Patch|Head|Options|All)\(\s*")]
    private static partial Regex VerbRouteRegex();
    [GeneratedRegex(@"\b(?:http|client|httpClient|c\.client|s\.client|h\.client)\.(?<verb>Get|Post|Head|PostForm)\(\s*|\bhttp\.(?<newreq>NewRequest(?:WithContext)?)\(\s*")]
    private static partial Regex ClientCallRegex();
    [GeneratedRegex(@"[A-Za-z_][\w.]*(?:\(\))?\s*\+\s*")]
    private static partial Regex ConcatRegex();
    [GeneratedRegex(@"fmt\.Sprintf\(\s*")]
    private static partial Regex SprintfRegex();
    [GeneratedRegex(@"\bTopic\s*:\s*")]
    private static partial Regex TopicFieldRegex();
    [GeneratedRegex(@"\b(?:nc|js|conn|natsConn|ch|channel|producer|consumer|sub|bus|broker|client)\.(?<op>Publish|PublishMsg|PublishWithContext|Subscribe|QueueSubscribe|Consume|Produce|Request|SubscribeTopics|ChanSubscribe)\(\s*(?:ctx\s*,\s*)?(?:""""\s*,\s*)?")]
    private static partial Regex PubSubRegex();
}
