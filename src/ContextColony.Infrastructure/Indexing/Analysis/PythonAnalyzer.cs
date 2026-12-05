using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;
using static ContextColony.Infrastructure.Indexing.Analysis.AnalysisKit;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>
/// Python analyzer. Python's block structure is indentation, so instead of brace matching we measure indentation
/// on the lexed text (strings/comments blanked — a docstring's odd indentation can't end a block early).
/// Recognizes FastAPI/Flask/Django routes, requests/httpx calls, SQLAlchemy/pydantic models and messaging clients.
/// </summary>
public sealed partial class PythonAnalyzer : ILanguageAnalyzer
{
    public string Name => "python";
    public bool CanAnalyze(SourceDocument document) => document.Language == "python";

    private static readonly (string Module, string Framework)[] ImportFrameworks =
    [
        ("fastapi", "FastAPI"), ("flask", "Flask"), ("django", "Django"), ("sqlalchemy", "SQLAlchemy"), ("pydantic", "Pydantic"), ("celery", "Celery"),
        ("kafka", "Kafka"), ("aiokafka", "Kafka"), ("confluent_kafka", "Kafka"), ("pika", "RabbitMQ"), ("aio_pika", "RabbitMQ"), ("redis", "Redis"),
        ("psycopg", "PostgreSQL"), ("psycopg2", "PostgreSQL"), ("asyncpg", "PostgreSQL"), ("pymongo", "MongoDB"), ("motor", "MongoDB"),
        ("requests", "requests"), ("httpx", "httpx"), ("aiohttp", "aiohttp"), ("starlette", "Starlette"), ("pandas", "pandas"), ("numpy", "NumPy"),
        ("torch", "PyTorch"), ("tensorflow", "TensorFlow"), ("boto3", "AWS SDK"), ("azure", "Azure SDK"), ("google.cloud", "Google Cloud SDK"),
        ("pytest", "pytest"), ("alembic", "Alembic"), ("grpc", "gRPC"), ("strawberry", "GraphQL"), ("graphene", "GraphQL"),
    ];

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var text = document.Content;
        var lex = Lexer.Lex(text, LexStyle.Python);
        var lines = new LineMap(text);
        var codeLines = lex.Code.Split('\n');
        var module = Regex.Replace(document.Path, @"\.py$", "").Replace('/', '.');

        Declarations(result, lex, lines, codeLines, module);
        Routes(document, result, lex, lines);
        HttpCalls(result, lex, lines);
        Messaging(result, lex, lines);
        ScanStringLiterals(result, lex, lines, document.Path);
        Profile(document, result, lex);
        return result;
    }

    private static int Indent(string line)
    {
        var n = 0;
        foreach (var c in line)
        {
            if (c == ' ') n++;
            else if (c == '\t') n += 4;
            else break;
        }
        return n;
    }

    // ------------------------------------------------------------------ declarations

    private static void Declarations(AnalysisResult result, LexResult lex, LineMap lines, string[] codeLines, string module)
    {
        var text = lex.Text;
        var stack = new List<(int Indent, string Name, bool IsClass)>();
        for (var i = 0; i < codeLines.Length; i++)
        {
            var line = codeLines[i];
            var m = DefRegex().Match(line);
            if (!m.Success) continue;
            var indent = Indent(line);
            while (stack.Count > 0 && stack[^1].Indent >= indent) stack.RemoveAt(stack.Count - 1);

            var isClass = m.Groups["kw"].Value == "class";
            var name = m.Groups["name"].Value;
            var startLine = i + 1;
            // decorators directly above
            var declStart = startLine;
            var decorators = new List<string>();
            for (var k = i - 1; k >= 0; k--)
            {
                var t = codeLines[k].Trim();
                if (t.StartsWith('@')) { declStart = k + 1; decorators.Insert(0, lines.Slice(text, k + 1, k + 1).Trim()); }
                else if (t.Length == 0 && k > 0 && codeLines[k - 1].Trim().StartsWith('@')) continue;
                else break;
            }
            // header may span lines until ':' at depth 0
            var headerEnd = i;
            var depth = 0;
            for (var k = i; k < codeLines.Length && k < i + 40; k++)
            {
                var done = false;
                foreach (var c in codeLines[k])
                {
                    if (c is '(' or '[' or '{') depth++;
                    else if (c is ')' or ']' or '}') depth--;
                }
                if (depth <= 0 && codeLines[k].TrimEnd().EndsWith(':')) { headerEnd = k; done = true; }
                if (done) break;
            }
            // block end = last non-blank line before a line with indentation <= def indentation
            var end = headerEnd;
            for (var k = headerEnd + 1; k < codeLines.Length; k++)
            {
                var t = codeLines[k];
                if (t.Trim().Length == 0) continue;
                if (Indent(t) <= indent) break;
                end = k;
            }
            var endLine = end + 1;
            var signature = Regex.Replace(lines.Slice(text, startLine, headerEnd + 1), @"\s+", " ").Trim();
            var parent = stack.Count > 0 ? string.Join(".", stack.Select(s => s.Name)) : null;
            var parentIsClass = stack.Count > 0 && stack[^1].IsClass;
            var fqn = parent is null ? $"{module}.{name}" : $"{module}.{parent}.{name}";
            var doc = Docstring(lex, lines, headerEnd + 2);
            var meta = new Dictionary<string, string>();
            if (decorators.Count > 0) meta["decorators"] = Truncate(string.Join(" ", decorators), 400);

            SymbolKind kind;
            if (isClass)
            {
                var bases = m.Groups["bases"].Value;
                meta["bases"] = bases;
                var body = lines.Slice(text, startLine, endLine);
                var tableMatch = TableNameRegex().Match(body);
                if (Regex.IsMatch(bases, @"\b(BaseModel|BaseSettings|TypedDict|NamedTuple|Schema)\b") || decorators.Any(d => d.Contains("dataclass")))
                {
                    kind = SymbolKind.Record;
                    if (bases.Contains("BaseModel")) meta["pydantic"] = "true";
                    meta["properties"] = Truncate(string.Join(",", FieldRegex().Matches(body).Select(f => $"{f.Groups[1].Value}:{f.Groups[2].Value.Trim()}")), 1500);
                    meta["dto"] = "true";
                }
                else kind = SymbolKind.Class;
                if (tableMatch.Success)
                {
                    var table = tableMatch.Groups[1].Value;
                    meta["table"] = table;
                    var tl = startLine + body[..tableMatch.Index].Count(c => c == '\n');
                    result.Facts.Add(Table(GraphEdgeKind.Reads, table, tl, $"class {name}: __tablename__ = \"{table}\"", 0.8));
                    result.Facts.Add(Table(GraphEdgeKind.Writes, table, tl, $"class {name}: __tablename__ = \"{table}\"", 0.8));
                    AddUnique(result.ProfileHints.Frameworks, "SQLAlchemy");
                }
            }
            else kind = parentIsClass ? SymbolKind.Method : SymbolKind.Function;

            result.Symbols.Add(new ExtractedSymbol(kind, name, fqn, declStart, endLine, Cap(lines.Slice(text, declStart, endLine)), Truncate(signature, 400), parent, doc, meta.Count == 0 ? null : meta));
            stack.Add((indent, name, isClass));
        }
    }

    private static string? Docstring(LexResult lex, LineMap lines, int bodyFirstLine)
    {
        if (bodyFirstLine > lines.LineCount) return null;
        var offset = lines.StartOf(bodyFirstLine);
        var s = lex.StringAt(offset);
        if (s is null)
        {
            // skip blank lines
            var code = lex.Code;
            var i = offset;
            while (i < code.Length && char.IsWhiteSpace(code[i])) i++;
            s = lex.StringAt(i);
        }
        return s is { Triple: true } ? Truncate(Regex.Replace(s.Value, @"[ \t]+", " ").Trim(), 2000) : null;
    }

    // ------------------------------------------------------------------ routes

    private static void Routes(SourceDocument doc, AnalysisResult result, LexResult lex, LineMap lines)
    {
        var code = lex.Code;
        var prefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in RouterDeclRegex().Matches(code))
        {
            var open = m.Index + m.Length - 1;
            var close = lex.MatchClose(open);
            if (close < 0) continue;
            var pm = Regex.Match(code[open..close], @"\b(?:prefix|url_prefix)\s*=\s*");
            if (pm.Success && lex.StringAt(open + pm.Index + pm.Length) is { } s) prefixes[m.Groups["var"].Value] = s.Value;
            else prefixes.TryAdd(m.Groups["var"].Value, "");
            AddUnique(result.ProfileHints.Frameworks, m.Groups["kind"].Value == "Blueprint" ? "Flask" : "FastAPI");
        }
        foreach (Match m in IncludeRouterRegex().Matches(code))
        {
            var open = m.Index + m.Length - 1;
            var close = lex.MatchClose(open);
            if (close < 0) continue;
            var args = code[(open + 1)..close];
            var target = Regex.Match(args, @"^\s*([\w.]+)").Groups[1].Value.Split('.').Last();
            var pm = Regex.Match(args, @"\b(?:prefix|url_prefix)\s*=\s*");
            if (pm.Success && lex.StringAt(open + 1 + pm.Index + pm.Length) is { } s && prefixes.ContainsKey(target))
                prefixes[target] = CombineRoute(s.Value, prefixes[target]);
        }

        foreach (Match m in RouteDecoratorRegex().Matches(code))
        {
            var recv = m.Groups["recv"].Value;
            var verb = m.Groups["verb"].Value.ToLowerInvariant();
            var open = m.Index + m.Length - 1;
            var close = lex.MatchClose(open);
            var path = lex.StringAt(open + 1)?.Value;
            if (path is null || close < 0) continue;
            var args = code[open..close];
            var verbs = new List<string>();
            if (verb is "route" or "api_route" or "add_url_rule")
            {
                var mm = Regex.Match(args, @"\bmethods\s*=\s*[\[(]");
                if (mm.Success)
                {
                    var listOpen = open + mm.Index + mm.Length - 1;
                    var listClose = lex.MatchClose(listOpen);
                    foreach (var s in lex.Strings.Where(s => s.Start > listOpen && s.Start < listClose)) verbs.Add(s.Value.ToUpperInvariant());
                }
                if (verbs.Count == 0) verbs.Add(verb == "api_route" ? "ANY" : "GET");
            }
            else if (verb == "websocket") verbs.Add("GET");
            else verbs.Add(verb.ToUpperInvariant());

            var handlerMatch = Regex.Match(code[close..Math.Min(code.Length, close + 800)], @"(?:async\s+)?def\s+(\w+)");
            var handler = handlerMatch.Success ? handlerMatch.Groups[1].Value : recv;
            if (verb == "add_url_rule")
            {
                var vf = Regex.Match(args, @"view_func\s*=\s*([\w.]+)");
                if (vf.Success) handler = vf.Groups[1].Value;
            }
            var responseModel = Regex.Match(args, @"response_model\s*=\s*([\w.\[\]]+)").Groups[1].Value;
            var requestTypes = "";
            if (handlerMatch.Success)
            {
                var defStart = close + handlerMatch.Index;
                var po = code.IndexOf('(', defStart);
                var pc = lex.MatchClose(po);
                if (po > 0 && pc > po)
                {
                    var paramList = lex.Text[(po + 1)..pc];
                    requestTypes = string.Join(",", Regex.Matches(paramList, @"\w+\s*:\s*([A-Z]\w+)").Select(x => x.Groups[1].Value)
                        .Where(t => t is not ("Request" or "Response" or "Session" or "AsyncSession" or "BackgroundTasks" or "UploadFile" or "Depends")).Distinct());
                    if (responseModel.Length == 0)
                    {
                        var ret = Regex.Match(lex.Text[pc..Math.Min(lex.Text.Length, pc + 200)], @"^\)\s*->\s*([^:]+):");
                        if (ret.Success) responseModel = ret.Groups[1].Value.Trim();
                    }
                }
            }
            var route = CombineRoute(prefixes.GetValueOrDefault(recv, ""), path);
            var line = lines.LineOf(m.Index);
            var endLine = handlerMatch.Success ? Math.Max(line, result.Symbols.FirstOrDefault(s => s.Name == handler && s.StartLine == line)?.EndLine ?? lines.LineOf(close + handlerMatch.Index)) : lines.LineOf(close);
            var framework = prefixes.ContainsKey(recv) || verb is "get" or "post" or "put" or "delete" or "patch" or "api_route" ? "fastapi" : "flask";
            if (doc.Content.Contains("from flask", StringComparison.Ordinal) || doc.Content.Contains("import flask", StringComparison.Ordinal)) framework = "flask";
            foreach (var v in verbs.Distinct())
            {
                var display = $"{v} {route}";
                var meta = new Dictionary<string, string>
                {
                    ["method"] = v, ["route"] = route, ["handler"] = handler, ["framework"] = framework, ["requestTypes"] = requestTypes, ["responseTypes"] = responseModel,
                };
                result.Symbols.Add(new ExtractedSymbol(SymbolKind.Endpoint, display, $"{v} {GraphKeys.NormalizeRoute(route)}", line, endLine, Cap(lines.Slice(lex.Text, line, endLine)),
                    $"{display} → {handler}", null, null, meta));
                result.Facts.Add(Exposes(v, route, line, TrimEvidence(lex.Text, m.Index), new() { ["handler"] = handler }));
            }
            AddUnique(result.ProfileHints.Frameworks, framework == "flask" ? "Flask" : "FastAPI");
        }

        // Django urls.py: path("api/orders/", views.list)
        if (FileName(doc.Path) == "urls.py")
        {
            foreach (Match m in DjangoPathRegex().Matches(code))
            {
                var s = lex.StringAt(m.Index + m.Length);
                if (s is null) continue;
                var route = "/" + Regex.Replace(s.Value, @"<(?:\w+:)?(\w+)>", "{$1}").TrimStart('^').TrimEnd('$');
                var line = lines.LineOf(m.Index);
                var meta = new Dictionary<string, string> { ["method"] = "ANY", ["route"] = route, ["handler"] = "django-view", ["framework"] = "django", ["requestTypes"] = "", ["responseTypes"] = "" };
                result.Symbols.Add(new ExtractedSymbol(SymbolKind.Endpoint, $"ANY {route}", $"ANY {GraphKeys.NormalizeRoute(route)}", line, line, lines.Slice(lex.Text, line, line).Trim(), $"ANY {route}", null, null, meta));
                result.Facts.Add(Exposes("ANY", route, line, TrimEvidence(lex.Text, m.Index)));
            }
        }
    }

    // ------------------------------------------------------------------ HTTP client calls

    private static void HttpCalls(AnalysisResult result, LexResult lex, LineMap lines)
    {
        var code = lex.Code;
        foreach (Match m in HttpCallRegex().Matches(code))
        {
            var verb = m.Groups["verb"].Value.ToUpperInvariant();
            var argStart = m.Index + m.Length;
            if (verb == "REQUEST")
            {
                var vs = lex.StringAt(argStart);
                if (vs is null) continue;
                verb = vs.Value.ToUpperInvariant();
                var comma = code.IndexOf(',', vs.End);
                if (comma < 0) continue;
                argStart = comma + 1;
            }
            var raw = RouteArg(lex, argStart);
            if (raw is null) continue;
            var route = CleanConsumerRoute(raw);
            if (route is null) continue;
            var line = lines.LineOf(m.Index);
            var evidence = TrimEvidence(lex.Text, m.Index);
            var meta = new Dictionary<string, string> { ["client"] = m.Groups["recv"].Value };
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
        if (m.Success && m.Index == offset && lex.StringAt(m.Index + m.Length) is { } t)
            return "{base}" + (t.Value.StartsWith('/') ? t.Value : "/" + t.Value);
        // urljoin(BASE, "/x")
        m = UrlJoinRegex().Match(lex.Code, offset);
        if (m.Success && m.Index == offset && lex.StringAt(m.Index + m.Length) is { } u)
            return "{base}" + (u.Value.StartsWith('/') ? u.Value : "/" + u.Value);
        return null;
    }

    // ------------------------------------------------------------------ messaging

    private static void Messaging(AnalysisResult result, LexResult lex, LineMap lines)
    {
        var code = lex.Code;
        void Scan(Regex r, bool publish, double conf = 0.85)
        {
            foreach (Match m in r.Matches(code))
            {
                var s = lex.StringAt(m.Index + m.Length);
                if (s is null || s.Value.Length == 0 || s.Value.Contains(' ')) continue;
                result.Facts.Add(Topic(publish, s.Value, lines.LineOf(m.Index), TrimEvidence(lex.Text, m.Index), conf));
            }
        }
        Scan(KafkaSendRegex(), true);
        Scan(KafkaConsumerRegex(), false);
        Scan(SubscribeRegex(), false, 0.75);
        Scan(RoutingKeyRegex(), true, 0.8);
        Scan(QueueConsumeRegex(), false, 0.8);
        Scan(PublishRegex(), true, 0.75);
    }

    // ------------------------------------------------------------------ profile

    private static void Profile(SourceDocument doc, AnalysisResult result, LexResult lex)
    {
        foreach (Match m in ImportRegex().Matches(lex.Code))
        {
            var mod = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            foreach (var (prefix, fw) in ImportFrameworks)
                if (mod == prefix || mod.StartsWith(prefix + ".", StringComparison.Ordinal)) AddUnique(result.ProfileHints.Frameworks, fw);
        }
        var file = FileName(doc.Path);
        if (lex.Code.Contains("__name__ == ", StringComparison.Ordinal) || file is "main.py" or "app.py" or "manage.py" or "wsgi.py" or "asgi.py" or "__main__.py"
            || Regex.IsMatch(lex.Code, @"\b(FastAPI|Flask)\s*\(|uvicorn\.run\s*\("))
            AddUnique(result.ProfileHints.EntryPoints, doc.Path);
    }

    [GeneratedRegex(@"^[ \t]*(?:async[ \t]+)?(?<kw>def|class)[ \t]+(?<name>[A-Za-z_]\w*)[ \t]*(?:\[[^\]]*\])?(?:\((?<bases>[^)]*)\)?)?")]
    private static partial Regex DefRegex();
    [GeneratedRegex(@"__tablename__\s*=\s*['""]([\w.]+)['""]")]
    private static partial Regex TableNameRegex();
    [GeneratedRegex(@"(?m)^[ \t]+([a-z_]\w*)\s*:\s*([^=\n#]+)")]
    private static partial Regex FieldRegex();
    [GeneratedRegex(@"(?<var>\w+)\s*=\s*(?<kind>APIRouter|Blueprint|FastAPI|Flask)\s*\(")]
    private static partial Regex RouterDeclRegex();
    [GeneratedRegex(@"\b\w+\.(?:include_router|register_blueprint)\s*\(")]
    private static partial Regex IncludeRouterRegex();
    [GeneratedRegex(@"@(?<recv>\w+)\.(?<verb>get|post|put|delete|patch|options|head|route|api_route|websocket)\s*\(|\b(?<recv>\w+)\.(?<verb>add_url_rule)\s*\(")]
    private static partial Regex RouteDecoratorRegex();
    [GeneratedRegex(@"\b(?:re_)?path\s*\(\s*(?=r?['""])")]
    private static partial Regex DjangoPathRegex();
    [GeneratedRegex(@"\b(?<recv>requests|httpx|session|client|self\.client|self\.session|self\.http|http_client|http|aiohttp_session|async_client|api)\.(?<verb>get|post|put|delete|patch|head|request)\s*\(\s*")]
    private static partial Regex HttpCallRegex();
    [GeneratedRegex(@"[A-Za-z_][\w.]*(?:\(\))?\s*\+\s*")]
    private static partial Regex ConcatRegex();
    [GeneratedRegex(@"(?:urljoin|urllib\.parse\.urljoin)\s*\(\s*[\w.]+\s*,\s*")]
    private static partial Regex UrlJoinRegex();
    [GeneratedRegex(@"\b(?:producer|kafka_producer|self\.producer)\.(?:send|send_and_wait|produce)\s*\(\s*(?:topic\s*=\s*)?")]
    private static partial Regex KafkaSendRegex();
    [GeneratedRegex(@"\b(?:KafkaConsumer|AIOKafkaConsumer)\s*\(\s*")]
    private static partial Regex KafkaConsumerRegex();
    [GeneratedRegex(@"\b(?:consumer|self\.consumer|pubsub|subscriber)\.subscribe\s*\(\s*\[?\s*(?:topics\s*=\s*\[?\s*)?")]
    private static partial Regex SubscribeRegex();
    [GeneratedRegex(@"\.basic_publish\s*\([^)]*?\brouting_key\s*=\s*")]
    private static partial Regex RoutingKeyRegex();
    [GeneratedRegex(@"\.(?:basic_consume|queue_declare)\s*\(\s*(?:queue\s*=\s*)?")]
    private static partial Regex QueueConsumeRegex();
    [GeneratedRegex(@"\b(?:publisher|bus|event_bus|broker)\.publish\s*\(\s*")]
    private static partial Regex PublishRegex();
    [GeneratedRegex(@"(?m)^\s*(?:from\s+([\w.]+)\s+import|import\s+([\w.]+))")]
    private static partial Regex ImportRegex();
}
