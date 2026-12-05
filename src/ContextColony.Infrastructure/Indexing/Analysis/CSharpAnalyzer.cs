using System.Text;
using System.Text.RegularExpressions;
using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static ContextColony.Infrastructure.Indexing.Analysis.AnalysisKit;
using SymbolKind = ContextColony.Domain.Enums.SymbolKind;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>
/// C# analyzer built on Roslyn <b>syntax trees only</b>. We deliberately avoid compilations/MSBuild workspaces:
/// those need package restore (= running untrusted build logic) and are 100× slower. Syntax is enough to find
/// types, members, attribute-routed controllers, minimal APIs, HttpClient calls, EF mappings, SQL and messaging —
/// the facts that matter for cross-repository understanding. Semantic precision is traded for safety and speed.
/// </summary>
public sealed partial class CSharpAnalyzer : ILanguageAnalyzer
{
    public string Name => "csharp-roslyn";
    public bool CanAnalyze(SourceDocument document) => document.Language == "csharp";

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.Parse);

    private static readonly Dictionary<string, string> MinimalApiVerbs = new()
    {
        ["MapGet"] = "GET", ["MapPost"] = "POST", ["MapPut"] = "PUT", ["MapDelete"] = "DELETE", ["MapPatch"] = "PATCH", ["Map"] = "ANY",
    };

    private static readonly Dictionary<string, string> HttpClientVerbs = new()
    {
        ["GetAsync"] = "GET", ["GetStringAsync"] = "GET", ["GetStreamAsync"] = "GET", ["GetByteArrayAsync"] = "GET", ["GetFromJsonAsync"] = "GET",
        ["GetFromJsonAsAsyncEnumerable"] = "GET", ["PostAsync"] = "POST", ["PostAsJsonAsync"] = "POST", ["PutAsync"] = "PUT", ["PutAsJsonAsync"] = "PUT",
        ["PatchAsync"] = "PATCH", ["PatchAsJsonAsync"] = "PATCH", ["DeleteAsync"] = "DELETE", ["DeleteFromJsonAsync"] = "DELETE",
    };

    private static readonly Dictionary<string, string> AttributeVerbs = new()
    {
        ["HttpGet"] = "GET", ["HttpPost"] = "POST", ["HttpPut"] = "PUT", ["HttpDelete"] = "DELETE", ["HttpPatch"] = "PATCH", ["HttpHead"] = "HEAD", ["HttpOptions"] = "OPTIONS",
    };

    private static readonly Dictionary<string, string> RefitVerbs = new()
    {
        ["Get"] = "GET", ["Post"] = "POST", ["Put"] = "PUT", ["Delete"] = "DELETE", ["Patch"] = "PATCH", ["Head"] = "HEAD", ["Options"] = "OPTIONS",
    };

    private static readonly (string Prefix, string Framework)[] UsingFrameworks =
    [
        ("Microsoft.AspNetCore", "ASP.NET Core"), ("Microsoft.EntityFrameworkCore", "EF Core"), ("MassTransit", "MassTransit"),
        ("MediatR", "MediatR"), ("Dapper", "Dapper"), ("Refit", "Refit"), ("Polly", "Polly"), ("Hangfire", "Hangfire"),
        ("Grpc", "gRPC"), ("Confluent.Kafka", "Kafka"), ("RabbitMQ.Client", "RabbitMQ"), ("Azure.Messaging.ServiceBus", "Azure Service Bus"),
        ("StackExchange.Redis", "Redis"), ("MongoDB.Driver", "MongoDB"), ("Npgsql", "Npgsql"), ("Microsoft.Data.SqlClient", "SqlClient"),
        ("Serilog", "Serilog"), ("FluentValidation", "FluentValidation"), ("AutoMapper", "AutoMapper"), ("Orleans", "Orleans"),
        ("Microsoft.Azure.Functions", "Azure Functions"), ("Microsoft.Azure.WebJobs", "Azure Functions"), ("Dapr", "Dapr"),
        ("Microsoft.AspNetCore.SignalR", "SignalR"), ("Microsoft.AspNetCore.Components", "Blazor"), ("Wolverine", "Wolverine"), ("NServiceBus", "NServiceBus"),
        ("Microsoft.Extensions.Hosting", ".NET Generic Host"), ("Xunit", "xUnit"), ("NUnit", "NUnit"),
    ];

    private static readonly HashSet<string> SimpleTypes = new(StringComparer.Ordinal)
    {
        "string", "int", "long", "short", "byte", "bool", "decimal", "double", "float", "Guid", "DateTime", "DateTimeOffset", "DateOnly", "TimeOnly",
        "TimeSpan", "CancellationToken", "HttpContext", "HttpRequest", "HttpResponse", "ClaimsPrincipal", "object", "Uri", "char", "uint", "ulong",
        "IFormFile", "IFormFileCollection", "Stream", "PipeReader",
    };

    public AnalysisResult Analyze(SourceDocument document)
    {
        var result = new AnalysisResult();
        var tree = CSharpSyntaxTree.ParseText(document.Content, ParseOptions, document.Path);
        var root = tree.GetCompilationUnitRoot();
        var ctx = new Ctx(document, result, root);

        CollectConstants(ctx);
        new DeclarationWalker(ctx).Visit(root);
        AnalyzeControllers(ctx);
        AnalyzeRefit(ctx);
        AnalyzeInvocations(ctx);
        AnalyzeEf(ctx);
        AnalyzeMessagingTypes(ctx);
        AnalyzeLiterals(ctx);
        AnalyzeProfile(ctx);
        return result;
    }

    private sealed class Ctx(SourceDocument doc, AnalysisResult result, CompilationUnitSyntax root)
    {
        public SourceDocument Doc { get; } = doc;
        public AnalysisResult Result { get; } = result;
        public CompilationUnitSyntax Root { get; } = root;
        public Dictionary<string, string> Constants { get; } = new(StringComparer.Ordinal);
        public HashSet<int> HttpLiteralPositions { get; } = [];
        public bool HasMinimalApi { get; set; }
        public bool HasControllers { get; set; }
    }

    // ------------------------------------------------------------------ helpers

    private static int Line(SyntaxNode n) => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    private static int EndLine(SyntaxNode n) => n.GetLocation().GetLineSpan().EndLinePosition.Line + 1;

    private static string AttrName(AttributeSyntax a)
    {
        var name = a.Name switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.Text,
            GenericNameSyntax g => g.Identifier.Text,
            IdentifierNameSyntax i => i.Identifier.Text,
            AliasQualifiedNameSyntax al => al.Name.Identifier.Text,
            _ => a.Name.ToString(),
        };
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^9] : name;
    }

    private static IEnumerable<AttributeSyntax> Attrs(SyntaxList<AttributeListSyntax> lists) => lists.SelectMany(l => l.Attributes);

    /// <summary>Best-effort constant evaluation: literals, interpolations (holes → {}), nameof, concatenation and same-file consts.</summary>
    private static string? Str(Ctx ctx, ExpressionSyntax? e)
    {
        switch (e)
        {
            case null: return null;
            case LiteralExpressionSyntax l when l.IsKind(SyntaxKind.StringLiteralExpression) || l.Token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken) || l.Token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken):
                return l.Token.ValueText;
            case InterpolatedStringExpressionSyntax i:
                var sb = new StringBuilder();
                foreach (var c in i.Contents)
                    sb.Append(c is InterpolatedStringTextSyntax t ? t.TextToken.ValueText : "{" + Regex.Replace(((InterpolationSyntax)c).Expression.ToString(), @"[^\w.]", "") + "}");
                return sb.ToString();
            case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AddExpression):
                var left = Str(ctx, b.Left) ?? "{" + b.Left.ToString() + "}";
                var right = Str(ctx, b.Right) ?? "{}";
                return left + right;
            case IdentifierNameSyntax id:
                return ctx.Constants.GetValueOrDefault(id.Identifier.Text);
            case MemberAccessExpressionSyntax m:
                return ctx.Constants.GetValueOrDefault(m.Name.Identifier.Text);
            case InvocationExpressionSyntax inv when inv.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" }:
                var arg = inv.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString();
                return arg?.Split('.').Last();
            case ParenthesizedExpressionSyntax p:
                return Str(ctx, p.Expression);
            default:
                return null;
        }
    }

    private static string? FirstStringArg(Ctx ctx, AttributeSyntax a, params string[] names)
    {
        if (a.ArgumentList is null) return null;
        foreach (var arg in a.ArgumentList.Arguments)
        {
            var argName = arg.NameEquals?.Name.Identifier.Text ?? arg.NameColon?.Name.Identifier.Text;
            if (argName != null && !names.Contains(argName, StringComparer.OrdinalIgnoreCase)) continue;
            var s = Str(ctx, arg.Expression);
            if (s != null) return s;
        }
        return null;
    }

    private static string DocOf(SyntaxNode node)
    {
        var sb = new StringBuilder();
        foreach (var trivia in node.GetLeadingTrivia())
        {
            if (!trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) && !trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)) continue;
            var text = trivia.ToFullString();
            text = Regex.Replace(text, @"^\s*///?\s?", "", RegexOptions.Multiline);
            text = Regex.Replace(text, @"<see\s+cref=""(?:[A-Z]:)?([^""]+)""\s*/>", "$1");
            text = Regex.Replace(text, @"<paramref\s+name=""([^""]+)""\s*/>", "$1");
            text = Regex.Replace(text, @"<param\s+name=""([^""]+)"">", "\n@param $1: ");
            text = Regex.Replace(text, @"<returns>", "\n@returns ");
            text = Regex.Replace(text, @"<[^>]+>", " ");
            sb.Append(text);
        }
        var doc = Regex.Replace(sb.ToString(), @"[ \t]+", " ").Trim();
        doc = Regex.Replace(doc, @"\n\s*\n+", "\n");
        return Truncate(doc, 2000);
    }

    private static string? UnwrapResponseType(TypeSyntax? type)
    {
        if (type is null) return null;
        var t = type.ToString().Replace(" ", "");
        // Task<T>, ValueTask<T>
        while (true)
        {
            var m = WrapperRegex().Match(t);
            if (!m.Success) break;
            t = m.Groups[1].Value;
        }
        if (t is "void" or "Task" or "ValueTask" or "IActionResult" or "ActionResult" or "IResult" or "object" or "dynamic") return null;
        if (t.StartsWith("Results<", StringComparison.Ordinal)) return ResultsInner(t);
        return t;
    }

    private static string? ResultsInner(string t)
    {
        var types = OkTypeRegex().Matches(t).Select(m => m.Groups[1].Value).Distinct().ToList();
        return types.Count == 0 ? null : string.Join(",", types);
    }

    private static bool IsComplexType(string type)
    {
        var t = type.TrimEnd('?');
        if (SimpleTypes.Contains(t)) return false;
        if (t.StartsWith("I", StringComparison.Ordinal) && t.Length > 1 && char.IsUpper(t[1])) return false; // services
        if (t.Contains('[') || t.StartsWith("List<string", StringComparison.Ordinal)) return false;
        return char.IsUpper(t[0]);
    }

    private static string Fqn(params string?[] parts) => string.Join(".", parts.Where(p => !string.IsNullOrEmpty(p)));

    // ------------------------------------------------------------------ constants

    private static void CollectConstants(Ctx ctx)
    {
        foreach (var f in ctx.Root.DescendantNodes().OfType<FieldDeclarationSyntax>())
        {
            var isConstLike = f.Modifiers.Any(SyntaxKind.ConstKeyword) || f.Modifiers.Any(SyntaxKind.StaticKeyword) && f.Modifiers.Any(SyntaxKind.ReadOnlyKeyword);
            if (!isConstLike) continue;
            foreach (var v in f.Declaration.Variables)
            {
                var s = Str(ctx, v.Initializer?.Value);
                if (s != null) ctx.Constants[v.Identifier.Text] = s;
            }
        }
        foreach (var l in ctx.Root.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
            foreach (var v in l.Declaration.Variables)
            {
                var s = Str(ctx, v.Initializer?.Value);
                if (s != null) ctx.Constants.TryAdd(v.Identifier.Text, s);
            }
    }

    // ------------------------------------------------------------------ declarations

    private sealed class DeclarationWalker(Ctx ctx) : CSharpSyntaxWalker
    {
        private readonly Stack<string> _ns = new();
        private readonly Stack<string> _types = new();

        private string Namespace => string.Join(".", _ns.Reverse());
        private string TypePath => string.Join(".", _types.Reverse());

        public override void VisitNamespaceDeclaration(NamespaceDeclarationSyntax node)
        {
            _ns.Push(node.Name.ToString());
            base.VisitNamespaceDeclaration(node);
            _ns.Pop();
        }

        public override void VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node)
        {
            _ns.Push(node.Name.ToString());
            base.VisitFileScopedNamespaceDeclaration(node);
            _ns.Pop();
        }

        public override void VisitClassDeclaration(ClassDeclarationSyntax node) => VisitType(node, SymbolKind.Class, () => base.VisitClassDeclaration(node));
        public override void VisitStructDeclaration(StructDeclarationSyntax node) => VisitType(node, SymbolKind.Struct, () => base.VisitStructDeclaration(node));
        public override void VisitInterfaceDeclaration(InterfaceDeclarationSyntax node) => VisitType(node, SymbolKind.Interface, () => base.VisitInterfaceDeclaration(node));
        public override void VisitRecordDeclaration(RecordDeclarationSyntax node) => VisitType(node, SymbolKind.Record, () => base.VisitRecordDeclaration(node));

        public override void VisitEnumDeclaration(EnumDeclarationSyntax node)
        {
            var fqn = Fqn(Namespace, TypePath, node.Identifier.Text);
            var members = string.Join(",", node.Members.Select(m => m.Identifier.Text));
            ctx.Result.Symbols.Add(new ExtractedSymbol(SymbolKind.Enum, node.Identifier.Text, fqn, Line(node), EndLine(node), Cap(node.ToString()),
                $"{node.Modifiers} enum {node.Identifier.Text}".Trim(), NullIfEmpty(TypePath), NullIfEmpty(DocOf(node)), new() { ["members"] = Truncate(members, 1000) }));
        }

        private void VisitType(TypeDeclarationSyntax node, SymbolKind kind, Action visitChildren)
        {
            var name = node.Identifier.Text;
            var fqn = Fqn(Namespace, TypePath, name);
            var keyword = node is RecordDeclarationSyntax r && r.ClassOrStructKeyword.Text.Length > 0 ? $"record {r.ClassOrStructKeyword.Text}" : node.Keyword.Text;
            var sig = $"{node.Modifiers} {keyword} {name}{node.TypeParameterList}{(node is RecordDeclarationSyntax rec ? rec.ParameterList?.ToString() : node.ParameterList?.ToString())}{(node.BaseList is null ? "" : " " + node.BaseList)}";
            sig = Regex.Replace(sig, @"\s+", " ").Trim();
            var meta = new Dictionary<string, string>();
            if (node.BaseList != null) meta["bases"] = Truncate(string.Join(",", node.BaseList.Types.Select(t => t.Type.ToString())), 500);

            var properties = node.Members.OfType<PropertyDeclarationSyntax>().ToList();
            var methods = node.Members.OfType<MethodDeclarationSyntax>().ToList();
            var positional = (node as RecordDeclarationSyntax)?.ParameterList?.Parameters.Select(p => $"{p.Identifier.Text}:{p.Type}").ToList() ?? [];
            var dtoLike = kind is SymbolKind.Record or SymbolKind.Class or SymbolKind.Struct && methods.Count == 0 && (properties.Count > 0 || positional.Count > 0);
            if (dtoLike)
            {
                var props = positional.Concat(properties.Select(p => $"{p.Identifier.Text}:{p.Type}")).ToList();
                meta["properties"] = Truncate(string.Join(",", props), 1500);
                meta["dto"] = "true";
            }
            var tableAttr = Attrs(node.AttributeLists).FirstOrDefault(a => AttrName(a) == "Table");
            if (tableAttr != null && FirstStringArg(ctx, tableAttr) is { } table) meta["table"] = table;

            ctx.Result.Symbols.Add(new ExtractedSymbol(kind, name, fqn, Line(node), EndLine(node), Cap(node.ToString()), sig,
                NullIfEmpty(TypePath) ?? NullIfEmpty(Namespace), NullIfEmpty(DocOf(node)), meta.Count == 0 ? null : meta));

            if (dtoLike && kind != SymbolKind.Struct)
            {
                foreach (var p in properties.Where(p => p.Modifiers.Any(SyntaxKind.PublicKeyword) || kind == SymbolKind.Interface))
                    ctx.Result.Symbols.Add(new ExtractedSymbol(SymbolKind.Property, p.Identifier.Text, fqn + "." + p.Identifier.Text, Line(p), EndLine(p),
                        p.ToString(), Regex.Replace($"{p.Modifiers} {p.Type} {p.Identifier.Text}", @"\s+", " ").Trim(), fqn, NullIfEmpty(DocOf(p))));
            }

            _types.Push(name);
            visitChildren();
            _types.Pop();
        }

        public override void VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            var sig = Regex.Replace($"{node.Modifiers} {node.ReturnType} {node.Identifier.Text}{node.TypeParameterList}{node.ParameterList}", @"\s+", " ").Trim();
            AddMember(node, node.Identifier.Text, sig);
            base.VisitMethodDeclaration(node);
        }

        public override void VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
        {
            var sig = Regex.Replace($"{node.Modifiers} {node.Identifier.Text}{node.ParameterList}", @"\s+", " ").Trim();
            AddMember(node, node.Identifier.Text + ".ctor", sig);
            base.VisitConstructorDeclaration(node);
        }

        private void AddMember(SyntaxNode node, string name, string sig)
        {
            var parent = Fqn(Namespace, TypePath);
            ctx.Result.Symbols.Add(new ExtractedSymbol(SymbolKind.Method, name, Fqn(parent, name), Line(node), EndLine(node), Cap(node.ToString()), sig,
                NullIfEmpty(parent), NullIfEmpty(DocOf(node))));
        }

        private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
    }

    // ------------------------------------------------------------------ controllers

    private static void AnalyzeControllers(Ctx ctx)
    {
        foreach (var cls in ctx.Root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            var attrs = Attrs(cls.AttributeLists).ToList();
            var name = cls.Identifier.Text;
            var bases = cls.BaseList?.Types.Select(t => t.Type.ToString()).ToList() ?? [];
            var isController = attrs.Any(a => AttrName(a) == "ApiController")
                               || name.EndsWith("Controller", StringComparison.Ordinal) && (bases.Any(b => b.EndsWith("Controller", StringComparison.Ordinal) || b.EndsWith("ControllerBase", StringComparison.Ordinal)) || attrs.Any(a => AttrName(a) == "Route"));
            if (!isController || cls.Modifiers.Any(SyntaxKind.AbstractKeyword)) continue;
            ctx.HasControllers = true;

            var controllerToken = name.EndsWith("Controller", StringComparison.Ordinal) ? name[..^10] : name;
            var area = attrs.Where(a => AttrName(a) == "Area").Select(a => FirstStringArg(ctx, a)).FirstOrDefault();
            var prefixes = attrs.Where(a => AttrName(a) is "Route" or "RoutePrefix").Select(a => FirstStringArg(ctx, a) ?? "").ToList();
            if (prefixes.Count == 0) prefixes.Add("");

            foreach (var method in cls.Members.OfType<MethodDeclarationSyntax>())
            {
                if (!method.Modifiers.Any(SyntaxKind.PublicKeyword) || method.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
                var mattrs = Attrs(method.AttributeLists).ToList();
                if (mattrs.Any(a => AttrName(a) == "NonAction")) continue;
                var verbs = new List<(string Verb, string? Template)>();
                foreach (var a in mattrs)
                {
                    var an = AttrName(a);
                    if (AttributeVerbs.TryGetValue(an, out var verb)) verbs.Add((verb, FirstStringArg(ctx, a, "template", "Template")));
                    else if (an == "AcceptVerbs" && a.ArgumentList != null)
                        foreach (var arg in a.ArgumentList.Arguments.Where(x => x.NameEquals is null))
                            if (Str(ctx, arg.Expression) is { } v) verbs.Add((v.ToUpperInvariant(), null));
                }
                var methodRoutes = mattrs.Where(a => AttrName(a) == "Route").Select(a => FirstStringArg(ctx, a) ?? "").ToList();
                if (verbs.Count == 0 && methodRoutes.Count == 0) continue;
                if (verbs.Count == 0) verbs.Add(("ANY", null));

                var actionName = method.Identifier.Text.EndsWith("Async", StringComparison.Ordinal) ? method.Identifier.Text[..^5] : method.Identifier.Text;
                var requestTypes = method.ParameterList.Parameters
                    .Where(p => p.Type != null && !Attrs(p.AttributeLists).Any(a => AttrName(a) is "FromServices" or "FromRoute" or "FromQuery" or "FromHeader" or "FromKeyedServices")
                                && (Attrs(p.AttributeLists).Any(a => AttrName(a) is "FromBody" or "FromForm") || IsComplexType(p.Type.ToString())))
                    .Select(p => p.Type!.ToString()).Distinct().ToList();
                var responseTypes = new List<string>();
                if (UnwrapResponseType(method.ReturnType) is { } rt) responseTypes.Add(rt);
                foreach (var a in mattrs.Where(a => AttrName(a) is "ProducesResponseType" or "Produces"))
                {
                    if (a.Name is GenericNameSyntax g) responseTypes.AddRange(g.TypeArgumentList.Arguments.Select(x => x.ToString()));
                    var typeOf = a.ArgumentList?.Arguments.Select(x => x.Expression).OfType<TypeOfExpressionSyntax>().FirstOrDefault();
                    if (typeOf != null) responseTypes.Add(typeOf.Type.ToString());
                }

                foreach (var prefix in prefixes)
                foreach (var (verb, template) in verbs)
                {
                    var templates = template != null ? [template] : methodRoutes.Count > 0 ? methodRoutes : new List<string> { "" };
                    foreach (var t in templates)
                    {
                        var route = CombineRoute(prefix, t);
                        route = Regex.Replace(route, @"\[controller\]", controllerToken, RegexOptions.IgnoreCase);
                        route = Regex.Replace(route, @"\[action\]", actionName, RegexOptions.IgnoreCase);
                        if (area != null) route = Regex.Replace(route, @"\[area\]", area, RegexOptions.IgnoreCase);
                        AddEndpoint(ctx, verb, route, $"{name}.{method.Identifier.Text}", requestTypes, responseTypes.Distinct().ToList(), method, "aspnetcore-controller");
                    }
                }
            }
        }
    }

    private static void AddEndpoint(Ctx ctx, string verb, string route, string handler, IReadOnlyCollection<string> requestTypes, IReadOnlyCollection<string> responseTypes, SyntaxNode node, string framework)
    {
        var normalized = GraphKeys.NormalizeRoute(route);
        var meta = new Dictionary<string, string>
        {
            ["method"] = verb, ["route"] = route.StartsWith('/') ? route : "/" + route, ["handler"] = handler, ["framework"] = framework,
            ["requestTypes"] = string.Join(",", requestTypes), ["responseTypes"] = string.Join(",", responseTypes),
        };
        var display = $"{verb} {meta["route"]}";
        ctx.Result.Symbols.Add(new ExtractedSymbol(SymbolKind.Endpoint, display, $"{verb} {normalized}", Line(node), EndLine(node), Cap(node.ToString()),
            $"{display} → {handler}", handler.Contains('.') ? handler[..handler.LastIndexOf('.')] : null, null, meta));
        ctx.Result.Facts.Add(Exposes(verb, route, Line(node), $"{display} ({handler})", new() { ["handler"] = handler }));
    }

    // ------------------------------------------------------------------ Refit (typed HTTP clients)

    private static void AnalyzeRefit(Ctx ctx)
    {
        foreach (var iface in ctx.Root.DescendantNodes().OfType<InterfaceDeclarationSyntax>())
        foreach (var m in iface.Members.OfType<MethodDeclarationSyntax>())
        foreach (var a in Attrs(m.AttributeLists))
        {
            if (!RefitVerbs.TryGetValue(AttrName(a), out var verb)) continue;
            var route = FirstStringArg(ctx, a);
            if (route is null || CleanConsumerRoute(route) is not { } clean) continue;
            ctx.Result.Facts.Add(Consumes(verb, clean, Line(m), $"[{AttrName(a)}(\"{route}\")] {iface.Identifier.Text}.{m.Identifier.Text}",
                new() { ["client"] = "refit", ["responseTypes"] = UnwrapResponseType(m.ReturnType) ?? "" }));
        }
    }

    // ------------------------------------------------------------------ invocations: minimal APIs, http clients, messaging, EF hints

    private static void AnalyzeInvocations(Ctx ctx)
    {
        var groupPrefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var v in ctx.Root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
            if (v.Initializer?.Value is InvocationExpressionSyntax init && ContainsMapGroup(init))
                groupPrefixes[v.Identifier.Text] = ResolvePrefix(ctx, init, groupPrefixes);

        foreach (var inv in ctx.Root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var (receiver, name, generic) = Callee(inv);
            if (name is null) continue;
            var args = inv.ArgumentList.Arguments;

            // ---- minimal APIs
            if ((MinimalApiVerbs.TryGetValue(name, out var verb) || name == "MapMethods") && receiver != null && args.Count >= 2)
            {
                var template = Str(ctx, args[0].Expression);
                if (template != null && (name != "Map" || template.StartsWith('/')))
                {
                    var verbs = name == "MapMethods"
                        ? args[1].Expression.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>().Select(l => l.Token.ValueText.ToUpperInvariant()).ToList()
                        : [verb!];
                    var handlerArg = args[name == "MapMethods" ? Math.Min(2, args.Count - 1) : 1].Expression;
                    var (handler, req, resp) = DescribeHandler(ctx, handlerArg);
                    resp.AddRange(ProducesFromChain(inv));
                    var route = CombineRoute(ResolvePrefix(ctx, receiver, groupPrefixes), template);
                    ctx.HasMinimalApi = true;
                    var stmt = (SyntaxNode?)inv.FirstAncestorOrSelf<StatementSyntax>() ?? inv;
                    foreach (var v in verbs.DefaultIfEmpty("ANY"))
                        AddEndpoint(ctx, v, route, handler, req, resp.Distinct().ToList(), stmt, "aspnetcore-minimal-api");
                }
                continue;
            }
            if (name == "MapGrpcService" && generic != null)
            {
                ctx.Result.Facts.Add(Contract(generic, Line(inv), inv.ToString(), GraphEdgeKind.Exposes));
                AddUnique(ctx.Result.ProfileHints.Frameworks, "gRPC");
                continue;
            }

            // ---- HttpClient
            if (HttpClientVerbs.TryGetValue(name, out var httpVerb) && args.Count >= 1)
            {
                var recv = receiver?.ToString() ?? "";
                if (Regex.IsMatch(recv, "cache|redis|blob|storage|repository|repo|db|store|session", RegexOptions.IgnoreCase)) continue;
                var raw = Str(ctx, args[0].Expression);
                if (raw is null) continue;
                AddHttpConsume(ctx, httpVerb, raw, inv, generic);
                continue;
            }

            // ---- messaging
            AnalyzeMessagingInvocation(ctx, inv, name, generic, args);

            // ---- databases / infrastructure hints
            switch (name)
            {
                case "UseNpgsql": AddUnique(ctx.Result.ProfileHints.Databases, "PostgreSQL"); break;
                case "UseSqlServer" or "UseAzureSql": AddUnique(ctx.Result.ProfileHints.Databases, "SQL Server"); break;
                case "UseSqlite": AddUnique(ctx.Result.ProfileHints.Databases, "SQLite"); break;
                case "UseMySql" or "UseMySQL": AddUnique(ctx.Result.ProfileHints.Databases, "MySQL"); break;
                case "UseCosmos": AddUnique(ctx.Result.ProfileHints.Databases, "Cosmos DB"); break;
                case "UseOracle": AddUnique(ctx.Result.ProfileHints.Databases, "Oracle"); break;
                case "AddStackExchangeRedisCache" or "AddRedis": AddUnique(ctx.Result.ProfileHints.Databases, "Redis"); break;
                case "AddHostedService": AddUnique(ctx.Result.ProfileHints.Frameworks, "Hosted services"); break;
                case "AddMassTransit": AddUnique(ctx.Result.ProfileHints.Frameworks, "MassTransit"); break;
                case "AddSignalR": AddUnique(ctx.Result.ProfileHints.Frameworks, "SignalR"); break;
                case "AddGrpc": AddUnique(ctx.Result.ProfileHints.Frameworks, "gRPC"); break;
                case "MapControllers": AddUnique(ctx.Result.ProfileHints.Frameworks, "ASP.NET Core MVC"); break;
            }
        }

        // new HttpRequestMessage(HttpMethod.Post, "api/x")
        foreach (var oc in ctx.Root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
        {
            if (oc is ObjectCreationExpressionSyntax obj)
            {
                var tn = obj.Type.ToString();
                if (tn.EndsWith("HttpRequestMessage", StringComparison.Ordinal) && obj.ArgumentList?.Arguments.Count >= 2)
                {
                    var methodExpr = obj.ArgumentList.Arguments[0].Expression.ToString();
                    var m = methodExpr.Contains("HttpMethod.") ? methodExpr[(methodExpr.LastIndexOf('.') + 1)..].ToUpperInvariant() : "ANY";
                    if (Str(ctx, obj.ArgumentList.Arguments[1].Expression) is { } raw) AddHttpConsume(ctx, m, raw, obj, null);
                }
                else if (obj.Initializer != null && MessageTypeRegex().IsMatch(tn))
                    MessageInitializer(ctx, obj.Initializer, tn);
                else if ((tn == "Uri" || tn == "System.Uri") && obj.ArgumentList?.Arguments.Count >= 1 && obj.Parent is AssignmentExpressionSyntax asg
                         && asg.Left.ToString().EndsWith("BaseAddress", StringComparison.Ordinal) && Str(ctx, obj.ArgumentList.Arguments[0].Expression) is { } baseUrl)
                {
                    AddUrlFacts(ctx.Result, baseUrl, Line(obj), asg.ToString(), asEndpoint: false);
                }
            }
        }
    }

    private static void AddHttpConsume(Ctx ctx, string verb, string raw, SyntaxNode node, string? generic)
    {
        if (CleanConsumerRoute(raw) is not { } route) return;
        var line = Line(node);
        var meta = new Dictionary<string, string> { ["client"] = "HttpClient" };
        if (generic != null) meta["responseTypes"] = generic;
        if (HostOf(route) is { } host)
        {
            var cls = ClassifyHost(host);
            if (cls == HostClass.External) { AddUrlFacts(ctx.Result, route, line, node.ToString(), false); return; }
            if (cls == HostClass.InternalService) { ctx.Result.Facts.Add(Service(ServiceNameOf(host), line, Truncate(node.ToString(), 200))); meta["service"] = ServiceNameOf(host); }
        }
        ctx.Result.Facts.Add(Consumes(verb, route, line, Truncate(node.ToString(), 240), meta));
        foreach (var lit in node.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>()) ctx.HttpLiteralPositions.Add(lit.SpanStart);
    }

    private static (ExpressionSyntax? Receiver, string? Name, string? Generic) Callee(InvocationExpressionSyntax inv) => inv.Expression switch
    {
        MemberAccessExpressionSyntax m => (m.Expression, m.Name.Identifier.Text, (m.Name as GenericNameSyntax)?.TypeArgumentList.Arguments.FirstOrDefault()?.ToString()),
        GenericNameSyntax g => (null, g.Identifier.Text, g.TypeArgumentList.Arguments.FirstOrDefault()?.ToString()),
        IdentifierNameSyntax i => (null, i.Identifier.Text, null),
        MemberBindingExpressionSyntax mb => (null, mb.Name.Identifier.Text, (mb.Name as GenericNameSyntax)?.TypeArgumentList.Arguments.FirstOrDefault()?.ToString()),
        _ => (null, null, null),
    };

    private static bool ContainsMapGroup(ExpressionSyntax e) =>
        e.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(i => Callee(i).Name == "MapGroup");

    /// <summary>Walks a receiver chain (<c>app.MapGroup("/api").MapGroup("/orders").WithTags(..)</c>) accumulating MapGroup prefixes.</summary>
    private static string ResolvePrefix(Ctx ctx, ExpressionSyntax expr, Dictionary<string, string> groups)
    {
        switch (expr)
        {
            case IdentifierNameSyntax id:
                return groups.GetValueOrDefault(id.Identifier.Text, "");
            case InvocationExpressionSyntax inv when inv.Expression is MemberAccessExpressionSyntax ma:
                var parent = ResolvePrefix(ctx, ma.Expression, groups);
                if (ma.Name.Identifier.Text == "MapGroup")
                    return CombineRoute(parent, Str(ctx, inv.ArgumentList.Arguments.FirstOrDefault()?.Expression) ?? "").TrimEnd('/');
                return parent;
            case MemberAccessExpressionSyntax m:
                return groups.GetValueOrDefault(m.Name.Identifier.Text, "");
            default:
                return "";
        }
    }

    /// <summary>Handler name, request and response types for a minimal API delegate (lambda or method group).</summary>
    private static (string Handler, List<string> Request, List<string> Response) DescribeHandler(Ctx ctx, ExpressionSyntax handler)
    {
        var req = new List<string>();
        var resp = new List<string>();
        switch (handler)
        {
            case ParenthesizedLambdaExpressionSyntax lambda:
                foreach (var p in lambda.ParameterList.Parameters)
                    if (p.Type != null && !Attrs(p.AttributeLists).Any(a => AttrName(a) is "FromServices" or "FromRoute" or "FromQuery" or "FromHeader" or "FromKeyedServices")
                        && (Attrs(p.AttributeLists).Any(a => AttrName(a) is "FromBody" or "FromForm") || IsComplexType(p.Type.ToString()) && LooksLikeDto(ctx, p.Type.ToString())))
                        req.Add(p.Type.ToString());
                if (UnwrapResponseType(lambda.ReturnType) is { } rt) resp.Add(rt);
                resp.AddRange(TypedResultsIn(lambda));
                return ("lambda", req, resp);
            case SimpleLambdaExpressionSyntax simple:
                resp.AddRange(TypedResultsIn(simple));
                return ("lambda", req, resp);
            default:
                var name = handler.ToString();
                var shortName = name.Split('.').Last();
                var decl = ctx.Root.DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.Text == shortName);
                if (decl != null)
                {
                    foreach (var p in decl.ParameterList.Parameters)
                        if (p.Type != null && !Attrs(p.AttributeLists).Any(a => AttrName(a) is "FromServices" or "FromRoute" or "FromQuery" or "FromHeader")
                            && (Attrs(p.AttributeLists).Any(a => AttrName(a) is "FromBody" or "FromForm") || IsComplexType(p.Type.ToString()) && LooksLikeDto(ctx, p.Type.ToString())))
                            req.Add(p.Type.ToString());
                    if (UnwrapResponseType(decl.ReturnType) is { } rt2) resp.Add(rt2);
                    resp.AddRange(TypedResultsIn(decl));
                    var cls = decl.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.Text;
                    return (cls is null ? shortName : $"{cls}.{shortName}", req, resp);
                }
                return (name, req, resp);
        }
    }

    /// <summary>Request DTOs vs injected services: DTO names usually end with Request/Command/Dto/Model/Input or are declared records.</summary>
    private static bool LooksLikeDto(Ctx ctx, string type)
    {
        var t = type.TrimEnd('?');
        if (Regex.IsMatch(t, @"(Request|Command|Dto|DTO|Model|Input|Payload|Body|Form|Query)$")) return true;
        return ctx.Root.DescendantNodes().OfType<RecordDeclarationSyntax>().Any(r => r.Identifier.Text == t);
    }

    private static IEnumerable<string> TypedResultsIn(SyntaxNode body)
    {
        foreach (var inv in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (inv.Expression is not MemberAccessExpressionSyntax ma) continue;
            var recv = ma.Expression.ToString();
            if (recv is not ("Results" or "TypedResults")) continue;
            if (ma.Name.Identifier.Text is not ("Ok" or "Created" or "CreatedAtRoute" or "Accepted" or "Json")) continue;
            var arg = inv.ArgumentList.Arguments.LastOrDefault()?.Expression;
            if (arg is ObjectCreationExpressionSyntax oc) yield return oc.Type.ToString();
        }
    }

    private static IEnumerable<string> ProducesFromChain(InvocationExpressionSyntax inv)
    {
        SyntaxNode? node = inv;
        while (node?.Parent is MemberAccessExpressionSyntax ma && ma.Parent is InvocationExpressionSyntax outer)
        {
            if (ma.Name is GenericNameSyntax g && g.Identifier.Text is "Produces")
                foreach (var t in g.TypeArgumentList.Arguments) yield return t.ToString();
            node = outer;
        }
    }

    // ------------------------------------------------------------------ messaging

    private static void AnalyzeMessagingInvocation(Ctx ctx, InvocationExpressionSyntax inv, string name, string? generic, SeparatedSyntaxList<ArgumentSyntax> args)
    {
        var line = Line(inv);
        var evidence = Truncate(inv.ToString(), 200);
        string? Arg(int i) => i < args.Count ? Str(ctx, args[i].Expression) : null;
        string? Named(string n) => args.FirstOrDefault(a => a.NameColon?.Name.Identifier.Text == n) is { } a ? Str(ctx, a.Expression) : null;

        switch (name)
        {
            case "Publish" or "PublishAsync" when !IsHttpOrUi(inv):
            {
                var topic = generic is not null ? Kebab(generic) :
                    args.FirstOrDefault()?.Expression is ObjectCreationExpressionSyntax oc ? Kebab(oc.Type.ToString()) : null;
                var conf = 0.8;
                if (topic is null && args.Count >= 2 && TopicOf(ctx, args[0].Expression) is { } t0) (topic, conf) = (t0.Topic, Math.Min(0.8, t0.Confidence));
                if (topic != null) ctx.Result.Facts.Add(Topic(true, topic, line, evidence, conf));
                break;
            }
            case "PublishEventAsync" when Arg(1) is { } daprTopic:
                ctx.Result.Facts.Add(Topic(true, daprTopic, line, evidence));
                break;
            case "Produce" or "ProduceAsync" when Arg(0) is { } kafkaTopic:
                ctx.Result.Facts.Add(Topic(true, kafkaTopic, line, evidence));
                break;
            case "CreateSender" when Arg(0) is { } q:
                ctx.Result.Facts.Add(Topic(true, q, line, evidence));
                break;
            case "CreateProcessor" or "CreateReceiver" or "CreateSessionProcessor" when Arg(0) is { } q2:
                ctx.Result.Facts.Add(Topic(false, q2, line, evidence));
                break;
            case "Subscribe" when Arg(0) is { } sub && !sub.Contains('/') && !sub.Contains(' '):
                ctx.Result.Facts.Add(Topic(false, sub, line, evidence, 0.7));
                break;
            case "BasicPublish" or "BasicPublishAsync":
            {
                var exchange = Named("exchange") ?? Arg(0);
                var routingKey = Named("routingKey") ?? Arg(1);
                var topic = !string.IsNullOrEmpty(exchange) ? exchange : routingKey;
                if (!string.IsNullOrEmpty(topic)) ctx.Result.Facts.Add(Topic(true, topic, line, evidence));
                break;
            }
            case "BasicConsume" or "BasicConsumeAsync" when (Named("queue") ?? Arg(0)) is { Length: > 0 } queue:
                ctx.Result.Facts.Add(Topic(false, queue, line, evidence));
                break;
            case "ReceiveEndpoint" when Arg(0) is { } endpoint:
                ctx.Result.Facts.Add(Topic(false, endpoint, line, evidence, 0.7));
                break;
            case "AddConsumer" when generic != null:
                // consumer registration — the consumer type itself is analyzed via IConsumer<T>
                break;
        }
    }

    /// <summary>
    /// Topic name for an expression: a resolvable string, else — when the value lives in another file — the kebab-cased
    /// member of a well-named constants holder (<c>Topics.OrderCreated</c> → <c>order-created</c>). Cross-file constants
    /// are invisible to a per-file analyzer; this convention recovers the common case at lower confidence.
    /// </summary>
    private static (string Topic, double Confidence)? TopicOf(Ctx ctx, ExpressionSyntax? e)
    {
        if (Str(ctx, e) is { Length: > 0 } s && !s.Contains(' ')) return (s, 0.85);
        if (e is MemberAccessExpressionSyntax m && TopicHolderRegex().IsMatch(m.Expression.ToString().Split('.').Last()))
            return (Kebab(m.Name.Identifier.Text), 0.65);
        return null;
    }

    /// <summary><c>new OutboxMessage { Topic = Topics.OrderCreated, ... }</c> — outbox/envelope rows are deferred publishes.</summary>
    private static void MessageInitializer(Ctx ctx, InitializerExpressionSyntax init, string typeName)
    {
        foreach (var a in init.Expressions.OfType<AssignmentExpressionSyntax>())
        {
            if (a.Left is not IdentifierNameSyntax { Identifier.Text: "Topic" or "TopicName" or "Exchange" or "RoutingKey" or "EventType" or "Subject" or "Destination" }) continue;
            if (TopicOf(ctx, a.Right) is not { } t) continue;
            ctx.Result.Facts.Add(Topic(true, t.Topic, Line(a), Truncate($"new {typeName} {{ {a} }}", 200), Math.Min(t.Confidence, 0.7)));
            return;
        }
    }

    [GeneratedRegex(@"(Outbox|Message|Envelope|Event|Notification)\w*$")]
    private static partial Regex MessageTypeRegex();

    [GeneratedRegex(@"^(Topics?|Queues?|Exchanges?|Subjects?|Channels?|Streams?|Events?|EventNames|TopicNames|QueueNames|MessageTypes)$")]
    private static partial Regex TopicHolderRegex();

    private static bool IsHttpOrUi(InvocationExpressionSyntax inv)
    {
        var recv = (inv.Expression as MemberAccessExpressionSyntax)?.Expression.ToString() ?? "";
        return Regex.IsMatch(recv, "(?i)http|client|mediator|signalr|hub|clients");
    }

    private static readonly string[] ConsumerInterfaces = ["IConsumer", "IHandleMessages", "IIntegrationEventHandler", "IEventHandler", "IMessageHandler", "IConsumeAsync"];

    private static void AnalyzeMessagingTypes(Ctx ctx)
    {
        foreach (var type in ctx.Root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (type.BaseList != null)
                foreach (var bt in type.BaseList.Types)
                    if (bt.Type is GenericNameSyntax g && ConsumerInterfaces.Contains(g.Identifier.Text))
                        foreach (var arg in g.TypeArgumentList.Arguments)
                            ctx.Result.Facts.Add(Topic(false, Kebab(arg.ToString()), Line(type), $"{type.Identifier.Text} : {g}", 0.8));
                    else if (bt.Type.ToString() is "BackgroundService" or "IHostedService")
                        AddUnique(ctx.Result.ProfileHints.Frameworks, "Background worker");

            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
            {
                foreach (var a in Attrs(method.AttributeLists))
                {
                    var an = AttrName(a);
                    string? topic = an switch
                    {
                        "Topic" => a.ArgumentList?.Arguments.Count >= 2 ? Str(ctx, a.ArgumentList.Arguments[1].Expression) : FirstStringArg(ctx, a),
                        "KafkaTrigger" => a.ArgumentList?.Arguments.Count >= 2 ? Str(ctx, a.ArgumentList.Arguments[1].Expression) : null,
                        "ServiceBusTrigger" or "RabbitMQTrigger" or "EventHubTrigger" or "QueueTrigger" => FirstStringArg(ctx, a),
                        _ => null,
                    };
                    if (!string.IsNullOrWhiteSpace(topic) && !topic.StartsWith('%')) ctx.Result.Facts.Add(Topic(false, topic, Line(method), $"[{a}] {method.Identifier.Text}"));
                }
                foreach (var p in method.ParameterList.Parameters)
                foreach (var a in Attrs(p.AttributeLists))
                {
                    var an = AttrName(a);
                    if (an is "ServiceBusTrigger" or "RabbitMQTrigger" or "EventHubTrigger" or "QueueTrigger" && FirstStringArg(ctx, a) is { } q && !q.StartsWith('%'))
                        ctx.Result.Facts.Add(Topic(false, q, Line(method), $"[{a}] {method.Identifier.Text}"));
                    if (an == "KafkaTrigger" && a.ArgumentList?.Arguments.Count >= 2 && Str(ctx, a.ArgumentList.Arguments[1].Expression) is { } kt)
                        ctx.Result.Facts.Add(Topic(false, kt, Line(method), $"[{a}] {method.Identifier.Text}"));
                    if (an is "HttpTrigger")
                    {
                        var route = a.ArgumentList?.Arguments.FirstOrDefault(x => x.NameEquals?.Name.Identifier.Text == "Route") is { } r ? Str(ctx, r.Expression) : null;
                        var verbs = a.ArgumentList?.Arguments.Where(x => x.NameEquals is null).Select(x => Str(ctx, x.Expression)).Where(x => x != null).Select(x => x!.ToUpperInvariant()).ToList() ?? [];
                        route ??= method.Identifier.Text;
                        foreach (var v in verbs.DefaultIfEmpty("ANY"))
                            AddEndpoint(ctx, v, CombineRoute("api", route), method.Identifier.Text, [], [], method, "azure-functions");
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------------ EF Core

    private static void AnalyzeEf(Ctx ctx)
    {
        var entityTables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var cls in ctx.Root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            var table = Attrs(cls.AttributeLists).FirstOrDefault(a => AttrName(a) == "Table");
            if (table != null && FirstStringArg(ctx, table) is { } t)
            {
                var schema = table.ArgumentList?.Arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.Text == "Schema") is { } s ? Str(ctx, s.Expression) : null;
                entityTables[cls.Identifier.Text] = schema is null ? t : $"{schema}.{t}";
            }
        }

        foreach (var inv in ctx.Root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var (receiver, name, _) = Callee(inv);
            if (name is not ("ToTable" or "ToView")) continue;
            var table = Str(ctx, inv.ArgumentList.Arguments.FirstOrDefault()?.Expression);
            if (table is null) continue;
            var schemaArg = inv.ArgumentList.Arguments.Count > 1 ? Str(ctx, inv.ArgumentList.Arguments[1].Expression) : null;
            if (schemaArg != null) table = $"{schemaArg}.{table}";
            var entity = receiver?.DescendantNodesAndSelf().OfType<GenericNameSyntax>().FirstOrDefault(g => g.Identifier.Text == "Entity")?.TypeArgumentList.Arguments.FirstOrDefault()?.ToString();
            entity ??= inv.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.BaseList?.Types.Select(b => b.Type).OfType<GenericNameSyntax>()
                .FirstOrDefault(g => g.Identifier.Text == "IEntityTypeConfiguration")?.TypeArgumentList.Arguments.FirstOrDefault()?.ToString();
            if (entity != null) entityTables[entity] = table;
            else
            {
                ctx.Result.Facts.Add(Table(GraphEdgeKind.Reads, table, Line(inv), inv.ToString(), 0.8));
                ctx.Result.Facts.Add(Table(GraphEdgeKind.Writes, table, Line(inv), inv.ToString(), 0.8));
            }
        }

        var hasDbContext = false;
        var mapped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in ctx.Root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
        {
            if (prop.Type is not GenericNameSyntax { Identifier.Text: "DbSet" } g) continue;
            hasDbContext = true;
            var entity = g.TypeArgumentList.Arguments.FirstOrDefault()?.ToString() ?? prop.Identifier.Text;
            var explicitTable = entityTables.TryGetValue(entity, out var t);
            var table = explicitTable ? t! : prop.Identifier.Text;
            mapped.Add(entity);
            var conf = explicitTable ? 0.85 : 0.6;
            var evidence = $"DbSet<{entity}> {prop.Identifier.Text}";
            ctx.Result.Facts.Add(Table(GraphEdgeKind.Reads, table, Line(prop), evidence, conf));
            ctx.Result.Facts.Add(Table(GraphEdgeKind.Writes, table, Line(prop), evidence, conf));
        }
        foreach (var (entity, table) in entityTables.Where(kv => !mapped.Contains(kv.Key)))
        {
            var node = ctx.Root.DescendantNodes().OfType<TypeDeclarationSyntax>().FirstOrDefault(c => c.Identifier.Text == entity);
            var line = node != null ? Line(node) : 1;
            ctx.Result.Facts.Add(Table(GraphEdgeKind.Reads, table, line, $"{entity} → {table}", 0.75));
            ctx.Result.Facts.Add(Table(GraphEdgeKind.Writes, table, line, $"{entity} → {table}", 0.75));
        }
        if (hasDbContext) AddUnique(ctx.Result.ProfileHints.Frameworks, "EF Core");
    }

    // ------------------------------------------------------------------ string literals: SQL + URLs

    private static void AnalyzeLiterals(Ctx ctx)
    {
        foreach (var token in ctx.Root.DescendantTokens())
        {
            if (!token.IsKind(SyntaxKind.StringLiteralToken) && !token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken)
                && !token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken) && !token.IsKind(SyntaxKind.InterpolatedStringTextToken)) continue;
            if (ctx.HttpLiteralPositions.Contains(token.SpanStart)) continue;
            var value = token.ValueText;
            if (value.Length < 8) continue;
            var line = token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            if (LooksLikeSql(value)) AddSqlFacts(ctx.Result, value, line);
            else if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (token.Parent?.FirstAncestorOrSelf<AttributeSyntax>() is not null) continue;
                AddUrlFacts(ctx.Result, value, line, Truncate(token.Parent?.Parent?.ToString() ?? value, 200), asEndpoint: false);
            }
        }
    }

    // ------------------------------------------------------------------ profile hints

    private static void AnalyzeProfile(Ctx ctx)
    {
        var hints = ctx.Result.ProfileHints;
        foreach (var u in ctx.Root.Usings.Select(u => u.Name?.ToString() ?? "")
                     .Concat(ctx.Root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().SelectMany(n => n.Usings).Select(u => u.Name?.ToString() ?? "")))
            foreach (var (prefix, fw) in UsingFrameworks)
                if (u.StartsWith(prefix, StringComparison.Ordinal)) AddUnique(hints.Frameworks, fw);

        if (ctx.HasControllers) AddUnique(hints.Frameworks, "ASP.NET Core");
        if (ctx.HasMinimalApi) { AddUnique(hints.Frameworks, "ASP.NET Core"); AddUnique(hints.Frameworks, "Minimal APIs"); }

        var hasTopLevel = ctx.Root.Members.OfType<GlobalStatementSyntax>().Any();
        var hasMain = ctx.Root.DescendantNodes().OfType<MethodDeclarationSyntax>().Any(m => m.Identifier.Text == "Main" && m.Modifiers.Any(SyntaxKind.StaticKeyword));
        if (hasTopLevel || hasMain) AddUnique(hints.EntryPoints, ctx.Doc.Path);
        var text = ctx.Doc.Content;
        if (text.Contains("WebApplication.CreateBuilder", StringComparison.Ordinal)) AddUnique(hints.Frameworks, "ASP.NET Core");
        if (text.Contains("Host.CreateApplicationBuilder", StringComparison.Ordinal) || text.Contains("Host.CreateDefaultBuilder", StringComparison.Ordinal))
            AddUnique(hints.Frameworks, ".NET Generic Host");
    }

    [GeneratedRegex(@"^(?:Task|ValueTask|ActionResult|IAsyncEnumerable)<(.+)>$")]
    private static partial Regex WrapperRegex();
    [GeneratedRegex(@"(?:Ok|Created|CreatedAtRoute|Accepted|AcceptedAtRoute|JsonHttpResult)<([^<>]+(?:<[^<>]+>)?)>")]
    private static partial Regex OkTypeRegex();
}
