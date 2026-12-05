using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;
using static ContextColony.Infrastructure.Indexing.Analysis.AnalysisKit;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>
/// Java/Kotlin analyzer: types and methods, Spring MVC / JAX-RS routes, Feign/RestTemplate/WebClient/Ktor clients,
/// Kafka/Rabbit/JMS listeners and templates, JPA <c>@Table</c>/<c>@Entity</c> mappings and SQL in <c>@Query</c> or strings.
/// </summary>
public sealed partial class JvmAnalyzer : ILanguageAnalyzer
{
    public string Name => "jvm";
    public bool CanAnalyze(SourceDocument document) => document.Language is "java" or "kotlin" or "scala";

    private static readonly (string Prefix, string Framework)[] ImportFrameworks =
    [
        ("org.springframework.boot", "Spring Boot"), ("org.springframework.web", "Spring MVC"), ("org.springframework.kafka", "Kafka"),
        ("org.springframework.amqp", "RabbitMQ"), ("org.springframework.data.jpa", "Spring Data JPA"), ("jakarta.persistence", "JPA"), ("javax.persistence", "JPA"),
        ("jakarta.ws.rs", "JAX-RS"), ("javax.ws.rs", "JAX-RS"), ("io.quarkus", "Quarkus"), ("io.micronaut", "Micronaut"), ("io.ktor", "Ktor"),
        ("org.springframework.cloud.openfeign", "OpenFeign"), ("org.apache.kafka", "Kafka"), ("com.rabbitmq", "RabbitMQ"), ("org.hibernate", "Hibernate"),
        ("reactor.core", "Project Reactor"), ("org.springframework.webflux", "Spring WebFlux"), ("io.grpc", "gRPC"), ("org.junit", "JUnit"),
    ];

    private static readonly HashSet<string> NotMethods = ["if", "for", "while", "switch", "catch", "synchronized", "return", "new", "else", "when", "try"];

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var text = document.Content;
        var lex = Lexer.Lex(text, LexStyle.Jvm);
        var lines = new LineMap(text);
        var code = lex.Code;
        var pkg = PackageRegex().Match(code) is { Success: true } pm ? pm.Groups[1].Value : FileStem(document.Path);

        var types = new List<(int Open, int Close, string Name, int DeclOffset)>();
        foreach (Match m in TypeRegex().Matches(code))
        {
            var name = m.Groups["name"].Value;
            var kw = m.Groups["kw"].Value;
            var mods = m.Groups["mods"].Value;
            var open = FindOpen(lex, m.Index + m.Length);
            var close = open < 0 ? -1 : lex.MatchClose(open);
            var endOffset = close < 0 ? lines.EndOf(lines.LineOf(m.Index)) : close;
            types.Add((open, close < 0 ? m.Index : close, name, m.Index));
            var kind = kw switch
            {
                "interface" => SymbolKind.Interface,
                "enum" => SymbolKind.Enum,
                "record" => SymbolKind.Record,
                "object" => SymbolKind.Class,
                _ => mods.Contains("data") ? SymbolKind.Record : SymbolKind.Class,
            };
            var startLine = lines.LineOf(m.Index);
            var endLine = lines.LineOf(endOffset);
            var sig = Regex.Replace(text[m.Index..Math.Min(text.Length, open < 0 ? m.Index + m.Length : open)], @"\s+", " ").Trim();
            var meta = new Dictionary<string, string>();
            var annotations = Annotations(text, lines, startLine);
            if (annotations.Length > 0) meta["annotations"] = annotations;
            if (kind == SymbolKind.Record) meta["dto"] = "true";
            var outer = types.Where(t => t.Open >= 0 && t.Open < m.Index && m.Index < t.Close).Select(t => t.Name).LastOrDefault();
            result.Symbols.Add(new ExtractedSymbol(kind, name, outer is null ? $"{pkg}.{name}" : $"{pkg}.{outer}.{name}", startLine, endLine,
                Cap(lines.Slice(text, startLine, endLine)), Truncate(sig, 400), outer ?? pkg, JavaDoc(text, lines, startLine), meta.Count == 0 ? null : meta));
        }

        foreach (Match m in MethodRegex().Matches(code).Concat(KotlinFunRegex().Matches(code)))
        {
            var name = m.Groups["name"].Value;
            if (NotMethods.Contains(name)) continue;
            var owner = types.Where(t => t.Open >= 0 && t.Open < m.Index && m.Index < t.Close).OrderByDescending(t => t.Open).FirstOrDefault();
            var paramOpen = m.Index + m.Length - 1;
            var paramClose = lex.MatchClose(paramOpen);
            if (paramClose < 0) continue;
            var j = paramClose + 1;
            while (j < code.Length && code[j] != '{' && code[j] != ';' && code[j] != '=' && j - paramClose < 300) j++;
            int close;
            if (j < code.Length && code[j] == '{') close = lex.MatchClose(j);
            else close = lines.EndOf(lines.LineOf(j < code.Length ? j : paramClose));
            if (close < 0) continue;
            var startLine = lines.LineOf(m.Index);
            var endLine = lines.LineOf(close);
            var sig = Regex.Replace(text[m.Index..Math.Min(text.Length, j)], @"\s+", " ").Trim();
            var parent = owner == default ? pkg : $"{pkg}.{owner.Name}";
            var annotations = Annotations(text, lines, startLine);
            result.Symbols.Add(new ExtractedSymbol(owner == default ? SymbolKind.Function : SymbolKind.Method, name, $"{parent}.{name}", startLine, endLine,
                Cap(lines.Slice(text, startLine, endLine)), Truncate(sig, 400), parent, JavaDoc(text, lines, startLine),
                annotations.Length > 0 ? new() { ["annotations"] = annotations } : null));
        }

        Routes(result, lex, lines, types);
        HttpCalls(result, lex, lines);
        Messaging(result, lex, lines);
        Jpa(result, lex, lines, types);
        ScanStringLiterals(result, lex, lines, document.Path);

        foreach (Match m in ImportRegex().Matches(code))
            foreach (var (prefix, fw) in ImportFrameworks)
                if (m.Groups[1].Value.StartsWith(prefix, StringComparison.Ordinal)) AddUnique(result.ProfileHints.Frameworks, fw);
        if (Regex.IsMatch(code, @"static\s+void\s+main\s*\(|(?m)^fun\s+main\s*\(|@SpringBootApplication")) AddUnique(result.ProfileHints.EntryPoints, document.Path);
        return result;
    }

    private static int FindOpen(LexResult lex, int from)
    {
        var code = lex.Code;
        var depth = 0;
        for (var i = from; i < code.Length && i < from + 2000; i++)
        {
            var c = code[i];
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (depth == 0 && c == '{') return i;
            else if (depth == 0 && c == ';') return -1;
            else if (depth == 0 && c == '\n' && i + 1 < code.Length)
            {
                // kotlin classes without bodies: `data class X(val a: Int)` followed by a blank line or another declaration
                var next = code[(i + 1)..Math.Min(code.Length, i + 200)].TrimStart();
                if (next.Length > 0 && !next.StartsWith('{') && !next.StartsWith(':') && !next.StartsWith(',') && !next.StartsWith("extends") && !next.StartsWith("implements") && !next.StartsWith("where") && !code[from..i].TrimEnd().EndsWith(',') && !code[from..i].TrimEnd().EndsWith(':') && Regex.IsMatch(next, @"^(@|class|data|fun|val|var|object|interface|enum|private|public|internal|sealed|abstract|open|\}|$)"))
                    return -1;
            }
        }
        return -1;
    }

    private static string Annotations(string text, LineMap lines, int startLine)
    {
        var list = new List<string>();
        for (var l = startLine; l >= Math.Max(1, startLine - 8); l--)
        {
            var s = lines.Slice(text, l, l).Trim();
            if (l != startLine && !s.StartsWith('@')) break;
            foreach (Match a in Regex.Matches(s, @"@\w+(?:\([^)]*\))?")) list.Insert(0, a.Value);
        }
        return Truncate(string.Join(" ", list.Distinct()), 400);
    }

    private static string? JavaDoc(string text, LineMap lines, int startLine)
    {
        // walk up over annotations
        var l = startLine - 1;
        while (l >= 1 && lines.Slice(text, l, l).Trim().StartsWith('@')) l--;
        if (l < 1 || !lines.Slice(text, l, l).Trim().EndsWith("*/", StringComparison.Ordinal)) return null;
        var end = l;
        while (l >= 1 && !lines.Slice(text, l, l).Contains("/**", StringComparison.Ordinal)) l--;
        if (l < 1) return null;
        var doc = Regex.Replace(lines.Slice(text, l, end), @"/\*\*|\*/|(?m)^\s*\*\s?", "").Trim();
        return doc.Length == 0 ? null : Truncate(doc, 2000);
    }

    // ------------------------------------------------------------------ routes (Spring / JAX-RS / Feign)

    private static void Routes(AnalysisResult result, LexResult lex, LineMap lines, List<(int Open, int Close, string Name, int DeclOffset)> types)
    {
        var code = lex.Code;
        var isFeign = code.Contains("@FeignClient", StringComparison.Ordinal);
        var classPrefixes = new Dictionary<string, string>();
        foreach (var t in types)
        {
            var header = code[Math.Max(0, t.DeclOffset - 600)..t.DeclOffset];
            var lastTypeEnd = Math.Max(header.LastIndexOf('}'), header.LastIndexOf(';'));
            if (lastTypeEnd >= 0) header = header[(lastTypeEnd + 1)..];
            var baseOffset = t.DeclOffset - header.Length;
            var rm = Regex.Match(header, @"@(?:RequestMapping|Path|FeignClient)\s*\(");
            if (!rm.Success) continue;
            var open = baseOffset + rm.Index + rm.Length - 1;
            classPrefixes[t.Name] = AnnotationPath(lex, open, isFeignAnnotation: rm.Value.Contains("FeignClient")) ?? "";
        }

        foreach (Match m in MappingRegex().Matches(code))
        {
            var owner = types.Where(t => t.Open >= 0 && t.Open < m.Index && m.Index < t.Close).OrderByDescending(t => t.Open).FirstOrDefault();
            if (owner == default) continue; // class-level annotation
            var ann = m.Groups["ann"].Value;
            var open = m.Groups["paren"].Success ? m.Index + m.Length - 1 : -1;
            var path = open >= 0 ? AnnotationPath(lex, open, false) ?? "" : "";
            var verb = ann switch
            {
                "GetMapping" or "GET" => "GET", "PostMapping" or "POST" => "POST", "PutMapping" or "PUT" => "PUT", "DeleteMapping" or "DELETE" => "DELETE",
                "PatchMapping" or "PATCH" => "PATCH", "HEAD" => "HEAD", "OPTIONS" => "OPTIONS", _ => "ANY",
            };
            if (ann == "RequestMapping" && open >= 0)
            {
                var close = lex.MatchClose(open);
                var rm = Regex.Match(code[open..Math.Max(open, close)], @"RequestMethod\.(\w+)");
                if (rm.Success) verb = rm.Groups[1].Value;
            }
            if (ann is "GET" or "POST" or "PUT" or "DELETE" or "PATCH" or "HEAD" or "OPTIONS")
            {
                // JAX-RS: path from a sibling @Path on the method
                var near = code[m.Index..Math.Min(code.Length, m.Index + 300)];
                var pm = Regex.Match(near, @"@Path\s*\(");
                if (pm.Success) path = AnnotationPath(lex, m.Index + pm.Index + pm.Length - 1, false) ?? "";
            }
            var after = m.Index + m.Length;
            var methodMatch = Regex.Match(code[after..Math.Min(code.Length, after + 600)], @"(?:fun\s+|\s)(\w+)\s*\(");
            var handler = methodMatch.Success ? $"{owner.Name}.{methodMatch.Groups[1].Value}" : owner.Name;
            var route = CombineRoute(classPrefixes.GetValueOrDefault(owner.Name, ""), path);
            var line = lines.LineOf(m.Index);
            var evidence = TrimEvidence(lex.Text, m.Index);
            if (isFeign)
            {
                result.Facts.Add(Consumes(verb, route, line, $"{evidence} (Feign {owner.Name})", new() { ["client"] = "feign" }));
                continue;
            }
            var endLine = result.Symbols.Where(s => s.Kind is SymbolKind.Method && s.StartLine >= line && s.StartLine <= line + 6).Select(s => s.EndLine).FirstOrDefault(line);
            var display = $"{verb} {route}";
            var meta = new Dictionary<string, string> { ["method"] = verb, ["route"] = route, ["handler"] = handler, ["framework"] = ann.EndsWith("Mapping") ? "spring" : "jax-rs", ["requestTypes"] = "", ["responseTypes"] = "" };
            if (methodMatch.Success)
            {
                var sigText = lex.Text[after..Math.Min(lex.Text.Length, after + methodMatch.Index + 400)];
                var body = Regex.Match(sigText, @"@RequestBody\s+(?:final\s+)?([\w<>.,? ]+?)\s+\w+[,)]");
                if (body.Success) meta["requestTypes"] = body.Groups[1].Value.Trim();
                var ret = Regex.Match(lex.Text[after..Math.Min(lex.Text.Length, after + methodMatch.Index + methodMatch.Length)], @"(?:public|protected|private)?\s*([\w<>.,? \[\]]+?)\s+\w+\s*\($");
                if (ret.Success) meta["responseTypes"] = Regex.Replace(ret.Groups[1].Value.Trim(), @"^(ResponseEntity|Mono|Flux|Optional)<(.+)>$", "$2");
            }
            result.Symbols.Add(new ExtractedSymbol(SymbolKind.Endpoint, display, $"{verb} {GraphKeys.NormalizeRoute(route)}", line, Math.Max(line, endLine),
                Cap(lines.Slice(lex.Text, line, Math.Max(line, endLine))), $"{display} → {handler}", owner.Name, null, meta));
            result.Facts.Add(Exposes(verb, route, line, evidence, new() { ["handler"] = handler }));
        }
    }

    /// <summary>First string in an annotation argument list, preferring value=/path=/url= named arguments.</summary>
    private static string? AnnotationPath(LexResult lex, int open, bool isFeignAnnotation)
    {
        var close = lex.MatchClose(open);
        if (close < 0) return null;
        var seg = lex.Code[open..close];
        foreach (var name in isFeignAnnotation ? new[] { "path", "url" } : ["value", "path"])
        {
            var nm = Regex.Match(seg, $@"\b{name}\s*=\s*[{{\[]?\s*");
            if (nm.Success && lex.StringAt(open + nm.Index + nm.Length) is { } s) return isFeignAnnotation && name == "url" ? GraphKeys.NormalizeRoute(s.Value) : s.Value;
        }
        if (isFeignAnnotation) return "";
        var first = lex.Strings.FirstOrDefault(s => s.Start > open && s.Start < close);
        if (first is null) return null;
        // ignore strings that belong to other named args (produces = "application/json")
        var before = lex.Code[open..first.Start];
        return Regex.IsMatch(before, @"\b(produces|consumes|name|headers|params)\s*=\s*[{\[]?\s*$") ? null : first.Value;
    }

    // ------------------------------------------------------------------ http clients

    private static void HttpCalls(AnalysisResult result, LexResult lex, LineMap lines)
    {
        var code = lex.Code;
        foreach (Match m in RestTemplateRegex().Matches(code))
        {
            var op = m.Groups["op"].Value;
            var verb = op.StartsWith("get") ? "GET" : op.StartsWith("post") ? "POST" : op.StartsWith("patch") ? "PATCH" : op == "put" ? "PUT" : op == "delete" ? "DELETE" : "ANY";
            var raw = RouteArg(lex, m.Index + m.Length);
            if (raw is null) continue;
            if (op == "exchange")
            {
                var close = lex.MatchClose(m.Index + m.Length - 1);
                var hm = Regex.Match(code[m.Index..Math.Max(m.Index, close)], @"HttpMethod\.(\w+)");
                if (hm.Success) verb = hm.Groups[1].Value;
            }
            AddConsume(result, lex, lines, verb, raw, m.Index, "resttemplate");
        }
        foreach (Match m in WebClientRegex().Matches(code))
        {
            var raw = RouteArg(lex, m.Index + m.Length);
            if (raw != null) AddConsume(result, lex, lines, m.Groups["verb"].Value.ToUpperInvariant(), raw, m.Index, "webclient");
        }
        foreach (Match m in KtorRegex().Matches(code))
        {
            var raw = RouteArg(lex, m.Index + m.Length);
            if (raw != null) AddConsume(result, lex, lines, m.Groups["verb"].Value.ToUpperInvariant(), raw, m.Index, "ktor");
        }
    }

    private static string? RouteArg(LexResult lex, int offset)
    {
        var s = lex.StringAt(offset);
        if (s != null) return Regex.Replace(s.Value, @"\$\{?(\w+)\}?", "{$1}");
        var m = Regex.Match(lex.Code[offset..Math.Min(lex.Code.Length, offset + 120)], @"^[A-Za-z_][\w.]*(?:\(\))?\s*\+\s*");
        if (m.Success && lex.StringAt(offset + m.Length) is { } t) return "{base}" + (t.Value.StartsWith('/') ? t.Value : "/" + t.Value);
        return null;
    }

    private static void AddConsume(AnalysisResult result, LexResult lex, LineMap lines, string verb, string raw, int offset, string client)
    {
        if (CleanConsumerRoute(raw.StartsWith("{base}", StringComparison.Ordinal) ? raw : raw) is not { } route) return;
        var line = lines.LineOf(offset);
        var evidence = TrimEvidence(lex.Text, offset);
        var meta = new Dictionary<string, string> { ["client"] = client };
        if (HostOf(route) is { } host)
        {
            var cls = ClassifyHost(host);
            if (cls == HostClass.External) { AddUrlFacts(result, route, line, evidence, false); return; }
            if (cls == HostClass.InternalService) { meta["service"] = ServiceNameOf(host); result.Facts.Add(Service(ServiceNameOf(host), line, evidence)); }
        }
        result.Facts.Add(Consumes(verb, route, line, evidence, meta));
    }

    // ------------------------------------------------------------------ messaging

    private static void Messaging(AnalysisResult result, LexResult lex, LineMap lines)
    {
        var code = lex.Code;
        foreach (Match m in ListenerRegex().Matches(code))
        {
            var open = m.Index + m.Length - 1;
            var close = lex.MatchClose(open);
            if (close < 0) continue;
            var seg = code[open..close];
            var named = Regex.Match(seg, @"\b(topics|queues|destination|value|topicPattern)\s*=");
            var from = named.Success ? open + named.Index : open;
            foreach (var s in lex.Strings.Where(s => s.Start > from && s.Start < close))
            {
                if (s.Value.Length == 0 || s.Value.StartsWith("${", StringComparison.Ordinal) || s.Value.Contains(' ')) continue;
                result.Facts.Add(Topic(false, s.Value, lines.LineOf(m.Index), TrimEvidence(lex.Text, m.Index)));
                if (!named.Success) break;
            }
        }
        foreach (Match m in TemplateSendRegex().Matches(code))
        {
            var s = lex.StringAt(m.Index + m.Length);
            if (s is null || s.Value.Length == 0 || s.Value.Contains(' ')) continue;
            result.Facts.Add(Topic(true, s.Value, lines.LineOf(m.Index), TrimEvidence(lex.Text, m.Index)));
        }
    }

    // ------------------------------------------------------------------ JPA

    private static void Jpa(AnalysisResult result, LexResult lex, LineMap lines, List<(int Open, int Close, string Name, int DeclOffset)> types)
    {
        var code = lex.Code;
        foreach (var t in types)
        {
            var header = code[Math.Max(0, t.DeclOffset - 400)..t.DeclOffset];
            var cut = Math.Max(header.LastIndexOf('}'), header.LastIndexOf(';'));
            if (cut >= 0) header = header[(cut + 1)..];
            var baseOffset = t.DeclOffset - header.Length;
            if (!header.Contains("@Entity", StringComparison.Ordinal) && !header.Contains("@Table", StringComparison.Ordinal)) continue;
            string table = t.Name;
            var tm = Regex.Match(header, @"@Table\s*\(");
            if (tm.Success)
            {
                var open = baseOffset + tm.Index + tm.Length - 1;
                var close = lex.MatchClose(open);
                var nm = close > 0 ? Regex.Match(code[open..close], @"\bname\s*=\s*") : Match.Empty;
                if (nm.Success && lex.StringAt(open + nm.Index + nm.Length) is { } s) table = s.Value;
            }
            var line = lines.LineOf(t.DeclOffset);
            var conf = tm.Success ? 0.85 : 0.6;
            result.Facts.Add(Table(GraphEdgeKind.Reads, table, line, $"@Entity {t.Name} → {table}", conf));
            result.Facts.Add(Table(GraphEdgeKind.Writes, table, line, $"@Entity {t.Name} → {table}", conf));
        }
    }

    [GeneratedRegex(@"(?m)^\s*package\s+([\w.]+)")]
    private static partial Regex PackageRegex();
    [GeneratedRegex(@"(?m)^\s*import\s+(?:static\s+)?([\w.]+)")]
    private static partial Regex ImportRegex();
    [GeneratedRegex(@"(?m)^[ \t]*(?<mods>(?:(?:public|private|protected|abstract|final|static|sealed|open|data|internal|inner|value|enum|annotation|non-sealed|strictfp)\s+)*)(?<kw>class|interface|enum|record|object)\s+(?<name>[A-Z]\w*)")]
    private static partial Regex TypeRegex();
    [GeneratedRegex(@"(?m)^[ \t]+(?:(?:public|private|protected|static|final|abstract|synchronized|default|native)\s+)+(?:<[^>]+>\s+)?[\w<>\[\]?,.\s]+?\s+(?<name>[a-zA-Z_]\w*)\s*\(")]
    private static partial Regex MethodRegex();
    [GeneratedRegex(@"(?m)^[ \t]*(?:(?:public|private|protected|internal|override|suspend|open|inline|abstract|operator|infix|tailrec|external)\s+)*fun\s+(?:<[^>]+>\s*)?(?:[\w.<>]+\.)?(?<name>\w+)\s*\(")]
    private static partial Regex KotlinFunRegex();
    [GeneratedRegex(@"@(?<ann>GetMapping|PostMapping|PutMapping|DeleteMapping|PatchMapping|RequestMapping|GET|POST|PUT|DELETE|PATCH|HEAD|OPTIONS)\b(?<paren>\s*\()?")]
    private static partial Regex MappingRegex();
    [GeneratedRegex(@"\.(?<op>getForObject|getForEntity|postForObject|postForEntity|postForLocation|put|delete|patchForObject|exchange)\s*\(\s*")]
    private static partial Regex RestTemplateRegex();
    [GeneratedRegex(@"\.(?<verb>get|post|put|delete|patch)\s*\(\s*\)\s*\.uri\s*\(\s*")]
    private static partial Regex WebClientRegex();
    [GeneratedRegex(@"\b(?:client|httpClient|ktorClient)\.(?<verb>get|post|put|delete|patch)\s*\(\s*")]
    private static partial Regex KtorRegex();
    [GeneratedRegex(@"@(?:KafkaListener|RabbitListener|JmsListener|SqsListener|StreamListener|Incoming)\s*\(")]
    private static partial Regex ListenerRegex();
    [GeneratedRegex(@"\b(?:kafkaTemplate|rabbitTemplate|jmsTemplate|streamBridge|producer|emitter)\.(?:send|convertAndSend|sendDefault)\s*\(\s*|@Outgoing\s*\(\s*")]
    private static partial Regex TemplateSendRegex();
}
