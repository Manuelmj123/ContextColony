using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;
using static ContextColony.Infrastructure.Indexing.Analysis.AnalysisKit;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>
/// TypeScript/JavaScript structural analyzer (lexical + regex, no Node.js execution). Running the TypeScript
/// compiler would mean executing tooling from the indexed repository's node_modules — exactly what we must not do.
/// A comment/string-aware lexer plus brace matching recovers declarations, routes (Express/Fastify/Nest/Next.js)
/// and HTTP calls (fetch/axios/Angular HttpClient) with good precision on idiomatic code.
/// </summary>
public sealed partial class TypeScriptAnalyzer : ILanguageAnalyzer
{
    public string Name => "typescript";
    public bool CanAnalyze(SourceDocument document) => document.Language is "typescript" or "javascript";

    private static readonly HashSet<string> DefaultServerNames = ["app", "router", "server", "fastify", "routes", "r", "api_router", "apiRouter"];
    private static readonly HashSet<string> DefaultClientNames = ["axios", "http", "api", "client", "apiClient", "httpClient", "instance", "$http", "ky", "request", "superagent", "agent", "fetcher", "this.http", "this.httpClient", "this.client", "this.api"];
    private static readonly HashSet<string> NotMethods = ["if", "for", "while", "switch", "catch", "function", "return", "constructor", "super", "else", "do", "try", "with", "typeof", "new", "await", "import", "export"];

    private static readonly (string Module, string Framework)[] ImportFrameworks =
    [
        ("react", "React"), ("react-dom", "React"), ("next", "Next.js"), ("@angular/core", "Angular"), ("vue", "Vue"), ("svelte", "Svelte"),
        ("express", "Express"), ("fastify", "Fastify"), ("@nestjs/core", "NestJS"), ("@nestjs/common", "NestJS"), ("koa", "Koa"), ("hono", "Hono"),
        ("kafkajs", "Kafka"), ("amqplib", "RabbitMQ"), ("@azure/service-bus", "Azure Service Bus"), ("prisma", "Prisma"), ("@prisma/client", "Prisma"),
        ("typeorm", "TypeORM"), ("sequelize", "Sequelize"), ("mongoose", "MongoDB"), ("pg", "PostgreSQL"), ("mysql2", "MySQL"), ("redis", "Redis"),
        ("ioredis", "Redis"), ("@tanstack/react-query", "React Query"), ("axios", "Axios"), ("graphql", "GraphQL"), ("@apollo/client", "Apollo GraphQL"),
        ("socket.io", "Socket.IO"), ("electron", "Electron"), ("react-native", "React Native"), ("@remix-run/react", "Remix"), ("nuxt", "Nuxt"),
    ];

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var text = document.Content;
        var lex = Lexer.Lex(text, LexStyle.JavaScript);
        var lines = new LineMap(text);
        var code = lex.Code;
        var isJsx = document.Path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase) || document.Path.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase);
        var module = ModuleName(document.Path);

        Declarations(document, result, lex, lines, module, isJsx);
        var (servers, clients) = ClassifyVariables(code);
        ServerRoutes(document, result, lex, lines, servers, clients);
        NestRoutes(result, lex, lines);
        NextRoutes(document, result, lex, lines);
        HttpCalls(result, lex, lines, clients, servers);
        Messaging(result, lex, lines);
        ScanStringLiterals(result, lex, lines, document.Path);
        Profile(document, result, lex, code);
        return result;
    }

    private static string ModuleName(string path)
    {
        var p = Regex.Replace(path, @"\.(d\.)?(ts|tsx|js|jsx|mjs|cjs|mts|cts)$", "");
        return p.Replace('/', '.');
    }

    // ------------------------------------------------------------------ declarations

    private static void Declarations(SourceDocument doc, AnalysisResult result, LexResult lex, LineMap lines, string module, bool isJsx)
    {
        var code = lex.Code;
        var text = lex.Text;
        var classRanges = new List<(int Start, int End, string Name)>();

        foreach (Match m in ClassRegex().Matches(code))
        {
            var name = m.Groups["name"].Value;
            var open = lex.IndexOf('{', m.Index + m.Length - 1);
            var close = lex.MatchClose(open);
            if (close < 0) close = code.Length - 1;
            classRanges.Add((open, close, name));
            var heritage = Regex.Replace(m.Groups["rest"].Value, @"\s+", " ").Trim();
            var isComponent = Regex.IsMatch(heritage, @"\b(React\.)?(Pure)?Component\b");
            AddSymbol(result, lines, text, isComponent ? SymbolKind.Component : SymbolKind.Class, name, $"{module}.{name}", m.Index, close,
                Regex.Replace(text[m.Index..Math.Min(open, text.Length)], @"\s+", " ").Trim(), null, Decorators(text, lines, m.Index));
        }

        foreach (Match m in FunctionRegex().Matches(code))
        {
            var name = m.Groups["name"].Value;
            var parenOpen = code.IndexOf('(', m.Index + m.Length - 1);
            var parenClose = lex.MatchClose(parenOpen);
            var open = parenClose < 0 ? -1 : lex.IndexOf('{', parenClose);
            var close = lex.MatchClose(open);
            if (close < 0) close = lines.EndOf(lines.LineOf(m.Index));
            var body = text[m.Index..Math.Min(close + 1, text.Length)];
            var kind = char.IsUpper(name[0]) && (isJsx || JsxReturnRegex().IsMatch(body)) ? SymbolKind.Component : SymbolKind.Function;
            var sig = Regex.Replace(text[m.Index..Math.Min(open > 0 ? open : m.Index + m.Length, text.Length)], @"\s+", " ").Trim();
            var parent = EnclosingClass(classRanges, m.Index);
            AddSymbol(result, lines, text, kind, name, parent is null ? $"{module}.{name}" : $"{module}.{parent}.{name}", m.Index, close, sig, parent, null);
        }

        foreach (Match m in ArrowRegex().Matches(code))
        {
            var name = m.Groups["name"].Value;
            var arrowEnd = m.Index + m.Length;
            var i = arrowEnd;
            while (i < code.Length && char.IsWhiteSpace(code[i])) i++;
            int close;
            if (i < code.Length && code[i] is '{' or '(') close = lex.MatchClose(i);
            else if (m.Value.TrimEnd().EndsWith("function", StringComparison.Ordinal))
            {
                var p = lex.MatchClose(code.IndexOf('(', i));
                close = lex.MatchClose(p < 0 ? -1 : lex.IndexOf('{', p));
            }
            else close = StatementEnd(code, i);
            if (close < 0) close = lines.EndOf(lines.LineOf(m.Index));
            var body = text[m.Index..Math.Min(close + 1, text.Length)];
            var kind = char.IsUpper(name[0]) && (JsxReturnRegex().IsMatch(body) || isJsx && body.Contains('<')) ? SymbolKind.Component : SymbolKind.Function;
            var sigEnd = Math.Min(arrowEnd, text.Length);
            AddSymbol(result, lines, text, kind, name, $"{module}.{name}", m.Index, close, Regex.Replace(text[m.Index..sigEnd], @"\s+", " ").Trim(), EnclosingClass(classRanges, m.Index), null);
        }

        foreach (Match m in InterfaceRegex().Matches(code))
        {
            var open = lex.IndexOf('{', m.Index + m.Length - 1);
            var close = lex.MatchClose(open);
            if (close < 0) continue;
            var name = m.Groups["name"].Value;
            AddSymbol(result, lines, text, SymbolKind.Interface, name, $"{module}.{name}", m.Index, close, Regex.Replace(text[m.Index..open], @"\s+", " ").Trim(), null, null,
                new() { ["properties"] = Truncate(MemberList(code[(open + 1)..close]), 1500) });
        }

        foreach (Match m in TypeAliasRegex().Matches(code))
        {
            var name = m.Groups["name"].Value;
            var i = m.Index + m.Length;
            while (i < code.Length && char.IsWhiteSpace(code[i])) i++;
            var close = i < code.Length && code[i] == '{' ? lex.MatchClose(i) : StatementEnd(code, i);
            if (close < 0) close = lines.EndOf(lines.LineOf(m.Index));
            AddSymbol(result, lines, text, SymbolKind.Record, name, $"{module}.{name}", m.Index, close, Regex.Replace(text[m.Index..Math.Min(m.Index + m.Length, text.Length)], @"\s+", " ").Trim() + " …", null, null);
        }

        foreach (Match m in EnumRegex().Matches(code))
        {
            var open = lex.IndexOf('{', m.Index + m.Length - 1);
            var close = lex.MatchClose(open);
            if (close < 0) continue;
            var name = m.Groups["name"].Value;
            AddSymbol(result, lines, text, SymbolKind.Enum, name, $"{module}.{name}", m.Index, close, $"enum {name}", null, null);
        }

        // class methods
        foreach (var (start, end, cls) in classRanges)
        {
            if (start < 0) continue;
            var body = code[(start + 1)..end];
            // brace depth relative to the class body: methods live at depth 0
            var depthAt = new int[body.Length + 1];
            for (int k = 0, d = 0; k < body.Length; k++) { depthAt[k] = d; if (body[k] == '{') d++; else if (body[k] == '}') d--; }
            foreach (Match m in MethodRegex().Matches(body))
            {
                var name = m.Groups["name"].Value;
                if (NotMethods.Contains(name) || depthAt[m.Groups["name"].Index] != 0) continue;
                var abs = start + 1 + m.Index;
                var parenOpen = code.IndexOf('(', abs + m.Groups["name"].Index - m.Index);
                var parenClose = lex.MatchClose(parenOpen);
                if (parenClose < 0) continue;
                var braceOpen = lex.IndexOf('{', parenClose, Math.Min(code.Length, parenClose + 300));
                if (braceOpen < 0) continue;
                var between = code[(parenClose + 1)..braceOpen];
                if (between.Contains(';') || between.Contains("=>")) continue;
                var close = lex.MatchClose(braceOpen);
                if (close < 0 || close > end) continue;
                var sig = Regex.Replace(text[abs..braceOpen], @"\s+", " ").Trim();
                AddSymbol(result, lines, text, SymbolKind.Method, name, $"{module}.{cls}.{name}", abs, close, sig, cls, null, Decorators(text, lines, abs));
            }
        }
    }

    private static Dictionary<string, string>? Decorators(string text, LineMap lines, int offset)
    {
        var line = lines.LineOf(offset);
        var decorators = new List<string>();
        for (var l = line - 1; l >= 1 && decorators.Count < 6; l--)
        {
            var s = lines.Slice(text, l, l).Trim();
            if (s.StartsWith('@')) decorators.Add(Truncate(s, 120));
            else if (s.Length > 0) break;
        }
        return decorators.Count == 0 ? null : new() { ["decorators"] = string.Join(" ", decorators.AsEnumerable().Reverse()) };
    }

    private static string MemberList(string body) =>
        string.Join(",", Regex.Matches(body, @"(?m)^\s*(?:readonly\s+)?([A-Za-z_$][\w$]*)(\??)\s*:\s*([^;,\n]+)").Select(m => $"{m.Groups[1].Value}{m.Groups[2].Value}:{m.Groups[3].Value.Trim()}"));

    private static string? EnclosingClass(List<(int Start, int End, string Name)> ranges, int offset) =>
        ranges.Where(r => r.Start < offset && offset < r.End).OrderByDescending(r => r.Start).Select(r => r.Name).FirstOrDefault();

    /// <summary>End of an expression statement: first ';' at depth 0, or a newline at depth 0 not followed by a continuation.</summary>
    private static int StatementEnd(string code, int from)
    {
        var depth = 0;
        for (var i = from; i < code.Length; i++)
        {
            var c = code[i];
            if (c is '(' or '{' or '[') depth++;
            else if (c is ')' or '}' or ']') { if (--depth < 0) return i - 1; }
            else if (depth == 0 && c == ';') return i;
            else if (depth == 0 && c == '\n')
            {
                var j = i + 1;
                while (j < code.Length && code[j] is ' ' or '\t' or '\r') j++;
                if (j >= code.Length || !(code[j] is '|' or '&' or '.' or '?' or ':' or '+' or '-' or '*' or '=')) return i;
            }
        }
        return code.Length - 1;
    }

    private static void AddSymbol(AnalysisResult result, LineMap lines, string text, SymbolKind kind, string name, string fqn, int start, int endOffset, string signature,
        string? parent, Dictionary<string, string>? meta, Dictionary<string, string>? extraMeta = null)
    {
        var startLine = lines.LineOf(start);
        var endLine = Math.Max(startLine, lines.LineOf(Math.Max(start, endOffset)));
        if (result.Symbols.Any(s => s.Name == name && s.StartLine == startLine)) return;
        if (extraMeta != null) { meta ??= []; foreach (var (k, v) in extraMeta) meta[k] = v; }
        result.Symbols.Add(new ExtractedSymbol(kind, name, fqn, startLine, endLine, Cap(lines.Slice(text, startLine, endLine)), Truncate(signature, 400), parent,
            JsDoc(text, lines, startLine), meta));
    }

    private static string? JsDoc(string text, LineMap lines, int startLine)
    {
        var end = lines.StartOf(startLine);
        var before = text[..end].TrimEnd();
        // skip decorators
        while (true)
        {
            var nl = before.LastIndexOf('\n');
            var last = before[(nl + 1)..].Trim();
            if (last.StartsWith('@')) before = nl < 0 ? "" : before[..nl].TrimEnd();
            else break;
        }
        if (!before.EndsWith("*/", StringComparison.Ordinal)) return null;
        var open = before.LastIndexOf("/**", StringComparison.Ordinal);
        if (open < 0) return null;
        var doc = before[(open + 3)..^2];
        doc = Regex.Replace(doc, @"(?m)^\s*\*\s?", "").Trim();
        return doc.Length == 0 ? null : Truncate(doc, 2000);
    }

    // ------------------------------------------------------------------ variable classification

    private static (HashSet<string> Servers, HashSet<string> Clients) ClassifyVariables(string code)
    {
        var servers = new HashSet<string>(DefaultServerNames);
        var clients = new HashSet<string>(DefaultClientNames);
        foreach (Match m in AssignmentRegex().Matches(code))
        {
            var name = m.Groups["name"].Value;
            var init = m.Groups["init"].Value;
            if (Regex.IsMatch(init, @"^(express\s*\(|express\.Router\s*\(|Router\s*\(|fastify\s*\(|Fastify\s*\(|new\s+(Hono|Router|KoaRouter|Koa|Elysia)\b|createServer|polka\s*\()"))
            { servers.Add(name); clients.Remove(name); }
            else if (Regex.IsMatch(init, @"^(axios\.create|ky\.create|ky\.extend|create(Api|Client|HttpClient)|new\s+HttpClient|got\.extend|wretch)"))
            { clients.Add(name); servers.Remove(name); }
        }
        return (servers, clients);
    }

    // ------------------------------------------------------------------ Express / Fastify / Koa / Hono routes

    private static void ServerRoutes(SourceDocument doc, AnalysisResult result, LexResult lex, LineMap lines, HashSet<string> servers, HashSet<string> clients)
    {
        var code = lex.Code;
        // same-file mounts: app.use('/api/orders', ordersRouter)
        var mounts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in UseMountRegex().Matches(code))
        {
            var s = lex.StringAt(m.Index + m.Length);
            if (s is null) continue;
            var after = code[(s.End)..Math.Min(code.Length, s.End + 120)];
            var target = Regex.Match(after, @"^\s*,\s*([A-Za-z_$][\w$]*)");
            if (target.Success) mounts[target.Groups[1].Value] = s.Value;
        }

        foreach (Match m in RouteCallRegex().Matches(code))
        {
            var recv = m.Groups["recv"].Value;
            if (!servers.Contains(recv) || clients.Contains(recv) && !DefaultServerNames.Contains(recv)) continue;
            var s = lex.StringAt(m.Index + m.Length);
            if (s is null || !s.Value.StartsWith('/') && s.Value != "*") continue;
            // client libraries also use .get('/x') — a server route always has a handler argument after the path
            var after = code[s.End..Math.Min(code.Length, s.End + 40)].TrimStart();
            if (!after.StartsWith(',')) continue;
            var verb = m.Groups["verb"].Value.ToUpperInvariant();
            if (verb == "ALL") verb = "ANY";
            var route = CombineRoute(mounts.GetValueOrDefault(recv, ""), s.Value);
            AddEndpoint(result, lex, lines, verb, route, recv, m.Index, "express");
        }

        // fastify.route({ method: 'GET', url: '/x' })
        foreach (Match m in RouteObjectRegex().Matches(code))
        {
            var open = m.Index + m.Length - 1;
            var close = lex.MatchClose(open);
            if (close < 0) continue;
            var seg = code[open..close];
            var urlM = Regex.Match(seg, @"\b(url|path)\s*:\s*");
            var methodM = Regex.Match(seg, @"\bmethod\s*:\s*");
            if (!urlM.Success) continue;
            var url = lex.StringAt(open + urlM.Index + urlM.Length)?.Value;
            var method = methodM.Success ? lex.StringAt(open + methodM.Index + methodM.Length)?.Value ?? "ANY" : "ANY";
            if (url is null || !url.StartsWith('/')) continue;
            AddEndpoint(result, lex, lines, method.ToUpperInvariant(), url, m.Groups["recv"].Value, m.Index, "fastify");
        }
    }

    private static void AddEndpoint(AnalysisResult result, LexResult lex, LineMap lines, string verb, string route, string handler, int offset, string framework)
    {
        var line = lines.LineOf(offset);
        var stmtEnd = StatementEnd(lex.Code, offset);
        var endLine = Math.Max(line, lines.LineOf(stmtEnd));
        if (endLine - line > 80) endLine = line + 80;
        var display = $"{verb} {(route.StartsWith('/') ? route : "/" + route)}";
        var meta = new Dictionary<string, string> { ["method"] = verb, ["route"] = route, ["handler"] = handler, ["framework"] = framework, ["requestTypes"] = "", ["responseTypes"] = "" };
        result.Symbols.Add(new ExtractedSymbol(SymbolKind.Endpoint, display, $"{verb} {GraphKeys.NormalizeRoute(route)}", line, endLine, Cap(lines.Slice(lex.Text, line, endLine)),
            display, null, null, meta));
        result.Facts.Add(Exposes(verb, route, line, TrimEvidence(lex.Text, offset), new() { ["handler"] = handler }));
        AddUnique(result.ProfileHints.Frameworks, framework switch { "express" => "Express", "fastify" => "Fastify", "nestjs" => "NestJS", "nextjs" => "Next.js", _ => framework });
    }

    // ------------------------------------------------------------------ NestJS

    private static void NestRoutes(AnalysisResult result, LexResult lex, LineMap lines)
    {
        var code = lex.Code;
        var controllers = new List<(int Offset, string Prefix)>();
        foreach (Match m in NestControllerRegex().Matches(code))
        {
            var after = m.Index + m.Length;
            var prefix = lex.StringAt(after)?.Value;
            if (prefix is null)
            {
                var close = lex.MatchClose(after - 1);
                if (close > 0)
                {
                    var pm = Regex.Match(code[after..close], @"\bpath\s*:\s*");
                    if (pm.Success) prefix = lex.StringAt(after + pm.Index + pm.Length)?.Value;
                }
            }
            controllers.Add((m.Index, prefix ?? ""));
        }
        if (controllers.Count == 0) return;

        foreach (Match m in NestVerbRegex().Matches(code))
        {
            var ctrl = controllers.LastOrDefault(c => c.Offset < m.Index);
            if (ctrl == default) continue;
            var verb = m.Groups["verb"].Value.ToUpperInvariant();
            if (verb == "ALL") verb = "ANY";
            var open = m.Index + m.Length - 1;
            var template = lex.StringAt(open + 1)?.Value ?? "";
            var close = lex.MatchClose(open);
            var after = close < 0 ? m.Index + m.Length : close + 1;
            var methodName = Regex.Match(code[after..Math.Min(code.Length, after + 600)], @"^(?:\s*@[\w.]+(?:\([^)]*\))?)*\s*(?:public\s+|private\s+|protected\s+)?(?:async\s+)?([A-Za-z_$][\w$]*)\s*\(");
            var handler = methodName.Success ? methodName.Groups[1].Value : "handler";
            AddEndpoint(result, lex, lines, verb, CombineRoute(ctrl.Prefix, template), handler, m.Index, "nestjs");
        }
    }

    // ------------------------------------------------------------------ Next.js route handlers / API routes

    private static void NextRoutes(SourceDocument doc, AnalysisResult result, LexResult lex, LineMap lines)
    {
        var path = doc.Path;
        string? route = null;
        var appMatch = Regex.Match(path, @"(?:^|/)app/(?<r>.*?)/?route\.(ts|js|tsx|jsx|mjs)$");
        var pagesMatch = Regex.Match(path, @"(?:^|/)pages/(?<r>api/.*?)\.(ts|js|tsx|jsx|mjs)$");
        if (appMatch.Success) route = "/" + appMatch.Groups["r"].Value;
        else if (pagesMatch.Success) route = "/" + Regex.Replace(pagesMatch.Groups["r"].Value, @"/index$", "");
        if (route is null) return;
        route = Regex.Replace(route, @"/\([^)]*\)", ""); // route groups (marketing)
        route = Regex.Replace(route, @"\[\.\.\.?(\w+)\]", "{$1}");
        route = Regex.Replace(route, @"\[(\w+)\]", "{$1}");
        if (appMatch.Success)
        {
            foreach (Match m in Regex.Matches(lex.Code, @"export\s+(?:async\s+)?(?:function\s+|const\s+)(GET|POST|PUT|DELETE|PATCH|HEAD|OPTIONS)\b"))
                AddEndpoint(result, lex, lines, m.Groups[1].Value, route, m.Groups[1].Value, m.Index, "nextjs");
        }
        else
        {
            var def = Regex.Match(lex.Code, @"export\s+default");
            if (def.Success) AddEndpoint(result, lex, lines, "ANY", route, "default", def.Index, "nextjs");
        }
    }

    // ------------------------------------------------------------------ HTTP calls

    private static void HttpCalls(AnalysisResult result, LexResult lex, LineMap lines, HashSet<string> clients, HashSet<string> servers)
    {
        var code = lex.Code;
        foreach (Match m in FetchRegex().Matches(code))
        {
            var argStart = m.Index + m.Length;
            var raw = RouteArg(lex, argStart);
            if (raw is null) continue;
            var close = lex.MatchClose(m.Index + m.Length - 1);
            var method = "GET";
            if (close > 0)
            {
                var mm = Regex.Match(code[argStart..close], @"\bmethod\s*:\s*");
                if (mm.Success) method = (lex.StringAt(argStart + mm.Index + mm.Length)?.Value ?? "ANY").ToUpperInvariant();
            }
            AddConsume(result, lex, lines, method, raw, m.Index, "fetch");
        }

        foreach (Match m in ClientCallRegex().Matches(code))
        {
            var recv = m.Groups["recv"].Value;
            var isClient = clients.Contains(recv) || recv.StartsWith("this.", StringComparison.Ordinal) && clients.Contains(recv);
            if (!isClient || servers.Contains(recv) && !clients.Contains(recv)) continue;
            var raw = RouteArg(lex, m.Index + m.Length);
            if (raw is null) continue;
            var verb = m.Groups["verb"].Value.ToUpperInvariant();
            if (verb == "REQUEST") verb = "ANY";
            AddConsume(result, lex, lines, verb, raw, m.Index, recv.Contains("http", StringComparison.OrdinalIgnoreCase) && recv.StartsWith("this.") ? "angular-httpclient" : recv);
        }

        // Service classes on a shared API base class: `class CartService extends PortalApi { list() { return this.request('Cart'); } }`.
        // The base class prepends the API base URL, so the literal is a path relative to it.
        if (ApiBaseClassRegex().IsMatch(code))
        {
            foreach (Match m in WrapperCallRegex().Matches(code))
            {
                var argStart = m.Index + m.Length;
                var s = lex.StringAt(argStart);
                if (s is null || !RelativeWrapperPathRegex().IsMatch(s.Value)) continue;
                var verb = m.Groups["verb"].Value.ToUpperInvariant();
                if (verb == "REQUEST")
                {
                    verb = "GET";
                    var close = lex.MatchClose(argStart - 1);
                    var comma = close > 0 ? code.IndexOf(',', s.End) : -1;
                    if (comma > 0 && comma < close && lex.StringAt(comma + 1) is { } second)
                        verb = HttpVerbs.Contains(second.Value.ToUpperInvariant()) ? second.Value.ToUpperInvariant() : "ANY";
                    else if (comma > 0 && comma < close)
                        verb = "ANY"; // method passed as a variable
                }
                var path = s.Value.TrimStart('/');
                AddConsume(result, lex, lines, verb, "/" + path, m.Index, "api-base-class");
            }
        }

        // axios({ url: '/x', method: 'post' }) / axios.request({...})
        foreach (Match m in AxiosObjectRegex().Matches(code))
        {
            var open = m.Index + m.Length - 1;
            var close = lex.MatchClose(open);
            if (close < 0) continue;
            var seg = code[open..close];
            var urlM = Regex.Match(seg, @"\burl\s*:\s*");
            if (!urlM.Success) continue;
            var raw = RouteArg(lex, open + urlM.Index + urlM.Length);
            if (raw is null) continue;
            var methodM = Regex.Match(seg, @"\bmethod\s*:\s*");
            var method = methodM.Success ? (lex.StringAt(open + methodM.Index + methodM.Length)?.Value ?? "ANY") : "GET";
            AddConsume(result, lex, lines, method.ToUpperInvariant(), raw, m.Index, "axios");
        }
    }

    /// <summary>A route argument: string/template literal, or <c>BASE + '/path'</c> concatenation (base dropped).</summary>
    private static string? RouteArg(LexResult lex, int offset)
    {
        var s = lex.StringAt(offset);
        if (s != null) return s.Value;
        var m = ConcatRegex().Match(lex.Code, offset);
        if (m.Success && m.Index == offset)
        {
            var t = lex.StringAt(m.Index + m.Length);
            if (t != null) return "${base}" + (t.Value.StartsWith('/') ? t.Value : "/" + t.Value);
        }
        return null;
    }

    private static void AddConsume(AnalysisResult result, LexResult lex, LineMap lines, string method, string raw, int offset, string client)
    {
        var route = CleanConsumerRoute(raw);
        if (route is null) return;
        var line = lines.LineOf(offset);
        var evidence = TrimEvidence(lex.Text, offset);
        var meta = new Dictionary<string, string> { ["client"] = client };
        if (raw.StartsWith("${", StringComparison.Ordinal)) meta["baseUrl"] = Regex.Match(raw, @"^\$\{([^}]*)\}").Groups[1].Value;
        if (HostOf(route) is { } host)
        {
            var cls = ClassifyHost(host);
            if (cls == HostClass.External) { AddUrlFacts(result, route, line, evidence, false); return; }
            if (cls == HostClass.Ignore && !host.StartsWith("localhost", StringComparison.Ordinal) && host != "127.0.0.1") return;
            if (cls == HostClass.InternalService) { meta["service"] = ServiceNameOf(host); result.Facts.Add(Service(ServiceNameOf(host), line, evidence)); }
        }
        result.Facts.Add(Consumes(method, route, line, evidence, meta));
    }

    // ------------------------------------------------------------------ messaging

    private static void Messaging(AnalysisResult result, LexResult lex, LineMap lines)
    {
        var code = lex.Code;
        // same-file string constants: const ORDER_CREATED = "order-created"
        var constants = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in ConstStringRegex().Matches(code))
            if (lex.StringAt(m.Index + m.Length) is { } cs && !cs.Value.Contains("${")) constants.TryAdd(m.Groups[1].Value, cs.Value);

        // a literal, a same-file constant, or (imported) SCREAMING_CASE constant → kebab name at lower confidence
        (string Name, double Conf)? TopicAt(int pos)
        {
            if (lex.StringAt(pos) is { } lit) return lit.Value.Length == 0 || lit.Value.Contains(' ') ? null : (lit.Value, 1.0);
            var id = IdentifierRegex().Match(code, pos);
            if (!id.Success || id.Index != pos) return null;
            var name = id.Groups[1].Value;
            if (constants.TryGetValue(name, out var v)) return v.Length == 0 || v.Contains(' ') ? null : (v, 0.95);
            if (Regex.IsMatch(name, "^[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+$") && !Regex.IsMatch(name, "(?:^|_)(?:QUEUE|URL|HOST|PORT|KEY)$"))
                return (name.ToLowerInvariant().Replace('_', '-'), 0.7);
            return null;
        }
        void Add(bool publish, Regex regex, double conf = 0.85)
        {
            foreach (Match m in regex.Matches(code))
            {
                if (TopicAt(m.Index + m.Length) is not { } t) continue;
                result.Facts.Add(Topic(publish, t.Name, lines.LineOf(m.Index), TrimEvidence(lex.Text, m.Index), Math.Round(conf * t.Conf, 2)));
            }
        }
        Add(false, BindQueueRegex(), 0.85); // amqp: bindQueue(queue, EXCHANGE, key) subscribes to the exchange
        // kafkajs: producer.send({ topic: 'x' }) / consumer.subscribe({ topic: 'x' })
        foreach (Match m in KafkaObjRegex().Matches(code))
        {
            var publish = m.Groups["op"].Value == "send";
            var open = m.Index + m.Length - 1;
            var close = lex.MatchClose(open);
            if (close < 0) continue;
            var tm = Regex.Match(code[open..close], @"\btopics?\s*:\s*\[?\s*");
            if (!tm.Success) continue;
            var s = lex.StringAt(open + tm.Index + tm.Length);
            if (s != null) result.Facts.Add(Topic(publish, s.Value, lines.LineOf(m.Index), TrimEvidence(lex.Text, m.Index)));
        }
        Add(true, PublishCallRegex());
        Add(false, ConsumeCallRegex());
        Add(false, NestEventRegex(), 0.8);
    }

    // ------------------------------------------------------------------ profile

    private static void Profile(SourceDocument doc, AnalysisResult result, LexResult lex, string code)
    {
        foreach (Match m in ImportRegex().Matches(code))
        {
            var s = lex.StringAt(m.Index + m.Length);
            if (s is null) continue;
            foreach (var (mod, fw) in ImportFrameworks)
                if (s.Value == mod || s.Value.StartsWith(mod + "/", StringComparison.Ordinal)) AddUnique(result.ProfileHints.Frameworks, fw);
        }
        var file = FileName(doc.Path);
        var depth = doc.Path.Count(c => c == '/');
        if (depth <= 1 && Regex.IsMatch(file, @"^(index|main|server|app)\.(ts|js|mjs|cjs|tsx|jsx)$")
            || Regex.IsMatch(code, @"\.listen\s*\(|createRoot\s*\(|ReactDOM\.render\s*\(|bootstrapApplication\s*\(|NestFactory\.create"))
            AddUnique(result.ProfileHints.EntryPoints, doc.Path);
    }

    // ------------------------------------------------------------------ regexes

    [GeneratedRegex(@"(?m)^[ \t]*(?:export\s+)?(?:default\s+)?(?:declare\s+)?(?:abstract\s+)?class\s+(?<name>[A-Za-z_$][\w$]*)(?<rest>[^{]*)\{")]
    private static partial Regex ClassRegex();
    [GeneratedRegex(@"(?m)^[ \t]*(?:export\s+)?(?:default\s+)?(?:async\s+)?function\s*\*?\s*(?<name>[A-Za-z_$][\w$]*)\s*(?:<[^>()]*>)?\s*\(")]
    private static partial Regex FunctionRegex();
    [GeneratedRegex(@"(?m)^[ \t]*(?:export\s+)?(?:const|let|var)\s+(?<name>[A-Za-z_$][\w$]*)\s*(?::\s*[^=\n]+?)?=\s*(?:async\s+)?(?:function\b|(?:<[^>()]*>\s*)?\([^()]*(?:\([^()]*\)[^()]*)*\)\s*(?::\s*[^=\n]+?)?=>|[A-Za-z_$][\w$]*\s*=>|(?:React\.)?(?:memo|forwardRef)\s*\()")]
    private static partial Regex ArrowRegex();
    [GeneratedRegex(@"(?m)^[ \t]*(?:export\s+)?(?:default\s+)?(?:declare\s+)?interface\s+(?<name>[A-Za-z_$][\w$]*)[^{]*\{")]
    private static partial Regex InterfaceRegex();
    [GeneratedRegex(@"(?m)^[ \t]*(?:export\s+)?(?:declare\s+)?type\s+(?<name>[A-Za-z_$][\w$]*)\s*(?:<[^=]*>)?\s*=")]
    private static partial Regex TypeAliasRegex();
    [GeneratedRegex(@"(?m)^[ \t]*(?:export\s+)?(?:declare\s+)?(?:const\s+)?enum\s+(?<name>[A-Za-z_$][\w$]*)\s*\{")]
    private static partial Regex EnumRegex();
    [GeneratedRegex(@"(?m)^[ \t]+(?:(?:public|private|protected|static|async|readonly|override|abstract|get|set)\s+)*(?<name>[A-Za-z_$][\w$]*)\s*(?:<[^>()]*>)?\s*\(")]
    private static partial Regex MethodRegex();
    [GeneratedRegex(@"return\s*\(?\s*<[A-Za-z>]|=>\s*\(?\s*<[A-Za-z>]|React\.createElement|\bh\(\s*['""]")]
    private static partial Regex JsxReturnRegex();
    [GeneratedRegex(@"(?:const|let|var)\s+(?<name>[A-Za-z_$][\w$]*)\s*(?::[^=\n]+)?=\s*(?:await\s+)?(?<init>[^;\n]{0,80})")]
    private static partial Regex AssignmentRegex();
    [GeneratedRegex(@"\b(?<recv>[A-Za-z_$][\w$]*)\.use\s*\(\s*(?=['""`])")]
    private static partial Regex UseMountRegex();
    [GeneratedRegex(@"\b(?<recv>[A-Za-z_$][\w$]*)\.(?<verb>get|post|put|delete|patch|all|options|head)\s*\(\s*(?=['""`])")]
    private static partial Regex RouteCallRegex();
    [GeneratedRegex(@"\b(?<recv>[A-Za-z_$][\w$]*)\.route\s*\(\s*\{")]
    private static partial Regex RouteObjectRegex();
    [GeneratedRegex(@"@Controller\s*\(\s*")]
    private static partial Regex NestControllerRegex();
    [GeneratedRegex(@"@(?<verb>Get|Post|Put|Delete|Patch|All|Options|Head)\s*\(")]
    private static partial Regex NestVerbRegex();
    private static readonly HashSet<string> HttpVerbs = ["GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS"];
    // a base class named like an HTTP API wrapper: PortalApi, OrdersClient, BaseHttpService (not "Component", "Error")
    [GeneratedRegex(@"\bclass\s+[A-Za-z_$][\w$]*\s+extends\s+[\w$.]*(?:Api|API|Client|Http|HttpService)\b")]
    private static partial Regex ApiBaseClassRegex();
    [GeneratedRegex(@"\b(?:this|super)\.(?<verb>request|get|post|put|delete|patch)\s*\(")]
    private static partial Regex WrapperCallRegex();
    // "Cart", "Cart/count", "Checkout/Quote/${id}" - a relative path, not a sentence, URL or file name
    [GeneratedRegex(@"^/?[A-Za-z_][\w\-]*(?:/(?:[\w\-.]+|\$\{[^}]*\}))*/?$")]
    private static partial Regex RelativeWrapperPathRegex();

    // fetch(...) and fetch-compatible helpers such as apiFetch(...) / authFetch(...)
    [GeneratedRegex(@"(?<![\w$.])(?:window\.)?(?:fetch|[a-z][A-Za-z0-9]*Fetch)\s*\(\s*")]
    private static partial Regex FetchRegex();
    [GeneratedRegex(@"(?<recv>(?:this\.)?[A-Za-z_$][\w$]*)\.(?<verb>get|post|put|delete|patch|head|options|request)\s*(?:<[^>()]*(?:<[^>()]*>)?[^>()]*>)?\s*\(\s*")]
    private static partial Regex ClientCallRegex();
    [GeneratedRegex(@"\baxios(?:\.request)?\s*\(\s*\{")]
    private static partial Regex AxiosObjectRegex();
    [GeneratedRegex(@"[A-Za-z_$][\w$.]*(?:\(\))?\s*\+\s*")]
    private static partial Regex ConcatRegex();
    [GeneratedRegex(@"\b(?:producer|kafkaProducer)\.(?<op>send)\s*\(\s*\{|\b(?:consumer|kafkaConsumer)\.(?<op>subscribe)\s*\(\s*\{")]
    private static partial Regex KafkaObjRegex();
    [GeneratedRegex(@"\b(?:channel|ch)\.(?:publish|sendToQueue)\s*\(\s*|\b(?:client|eventBus|bus|pubsub|publisher)\.(?:emit|publish)\s*\(\s*|\.createSender\s*\(\s*|\.topic\s*\(\s*(?=['""`][^'""`]+['""`]\s*\)\s*\.publish)")]
    private static partial Regex PublishCallRegex();
    [GeneratedRegex(@"\b(?:channel|ch)\.consume\s*\(\s*|\.createReceiver\s*\(\s*|\b(?:subscriber|eventBus|bus|pubsub)\.(?:subscribe|on)\s*\(\s*")]
    private static partial Regex ConsumeCallRegex();
    [GeneratedRegex(@"\b(?:const|let|var)\s+([A-Za-z_$][\w$]*)\s*(?::\s*string\s*)?=\s*")]
    private static partial Regex ConstStringRegex();
    [GeneratedRegex(@"(?>([A-Za-z_$][\w$]*))(?!\s*[.(\[])")]
    private static partial Regex IdentifierRegex();
    [GeneratedRegex(@"\b(?:channel|ch)\.bindQueue\s*\(\s*[^,()]+,\s*")]
    private static partial Regex BindQueueRegex();
    [GeneratedRegex(@"@(?:EventPattern|MessagePattern|OnEvent)\s*\(\s*")]
    private static partial Regex NestEventRegex();
    [GeneratedRegex(@"(?:\bimport\s+(?:[\w*{}\s,$]+\s+from\s+)?|\brequire\s*\(\s*|\bimport\s*\(\s*)(?=['""])")]
    private static partial Regex ImportRegex();
}
