using ContextColony.Application.Indexing;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Indexing.Analysis;
using ContextColony.Infrastructure.Indexing.Files;
using ContextColony.Infrastructure.Indexing.Git;
using ContextColony.Infrastructure.Indexing.Pipeline;

namespace ContextColony.Tests.Indexing;

public class GraphKeyMatchingTests
{
    [Theory]
    [InlineData("GET", "/api/Orders/{id:int}", "GET", "api/orders/${orderId}")]
    [InlineData("GET", "/api/orders/:id", "get", "/api/orders/{id}/")]
    [InlineData("POST", "/api/catalog/products", "POST", "http://catalog-service:8000/api/catalog/products?x=1")]
    [InlineData("GET", "/api/orders/<int:order_id>", "GET", "/api/orders/{}")]
    public void Provider_and_consumer_routes_normalize_to_the_same_key(string pm, string pr, string cm, string cr) =>
        Assert.Equal(GraphKeys.Endpoint(pm, pr), GraphKeys.Endpoint(cm, cr));

    [Fact]
    public void Analyzer_outputs_meet_at_the_same_node_across_languages()
    {
        var provider = AnalyzerTestKit.Analyze("Controllers/OrdersController.cs", """
            [ApiController, Route("api/orders")]
            public class OrdersController : ControllerBase
            {
                [HttpGet("{id:guid}")] public IActionResult Get(Guid id) => Ok();
            }
            """);
        var consumer = AnalyzerTestKit.Analyze("src/api.ts", "export const getOrder = (id: string) => fetch(`${BASE}/api/orders/${id}`);");
        Assert.Equal(provider.Keys(GraphEdgeKind.Exposes).Single(), consumer.Keys(GraphEdgeKind.Consumes).Single());
    }

    [Fact]
    public void Resolver_matches_any_method_and_gateway_prefixes()
    {
        string[] Seg(string r) => GraphKeys.NormalizeRoute(r).Split('/', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(0.95, CrossRepositoryResolver.MatchEndpoint("GET", Seg("/api/orders"), "GET", Seg("/api/orders")));
        Assert.Equal(0.85, CrossRepositoryResolver.MatchEndpoint("ANY", Seg("/api/orders"), "POST", Seg("/api/orders")));
        Assert.Equal(0.7, CrossRepositoryResolver.MatchEndpoint("GET", Seg("/gateway/orders-svc/api/orders/{}"), "GET", Seg("/api/orders/{id}")));
        Assert.Equal(0, CrossRepositoryResolver.MatchEndpoint("GET", Seg("/api/orders"), "POST", Seg("/api/orders")));
        Assert.Equal(0, CrossRepositoryResolver.MatchEndpoint("GET", Seg("/v2/orders"), "GET", Seg("/orders"))); // 1 segment is too weak
        Assert.Equal(0, CrossRepositoryResolver.MatchEndpoint("GET", Seg("/x/{}"), "GET", Seg("/{}/{}")));
    }

    [Fact]
    public void Resolver_links_repositories_by_endpoint_package_topic_and_service_name()
    {
        var web = new Repository { Name = "storefront-web" };
        var orders = new Repository { Name = "orders-api", Profile = new RepositoryProfile { ProvidesPackages = ["nuget:Acme.Contracts"] } };
        var billing = new Repository { Name = "billing-worker" };
        var refs = new (Guid, GraphEdgeKind, GraphNodeKind, string, string)[]
        {
            (orders.Id, GraphEdgeKind.Exposes, GraphNodeKind.Endpoint, "endpoint:GET /api/orders", "GET /api/orders"),
            (web.Id, GraphEdgeKind.Consumes, GraphNodeKind.Endpoint, "endpoint:ANY /bff/api/orders", "ANY /bff/api/orders"),
            (billing.Id, GraphEdgeKind.DependsOn, GraphNodeKind.Package, "package:nuget:acme.contracts", "nuget:Acme.Contracts"),
            (orders.Id, GraphEdgeKind.Publishes, GraphNodeKind.Topic, "topic:ordercreatedevent", "OrderCreatedEvent"),
            (billing.Id, GraphEdgeKind.Subscribes, GraphNodeKind.Topic, "topic:order-created", "order-created"),
            (web.Id, GraphEdgeKind.Calls, GraphNodeKind.Service, "service:orders-api", "orders-api"),
        };
        var links = CrossRepositoryResolver.Compute([web, orders, billing], refs);
        Assert.Contains(links, l => l.SourceRepo == web.Id && l.TargetRepo == orders.Id && l.Kind == GraphEdgeKind.Calls && l.Evidence.StartsWith("resolver:"));
        Assert.Contains(links, l => l.SourceRepo == billing.Id && l.TargetRepo == orders.Id && l.Kind == GraphEdgeKind.DependsOn);
        Assert.Contains(links, l => l.SourceRepo == orders.Id && l.TargetRepo == billing.Id && l.Kind == GraphEdgeKind.Publishes && l.Confidence < 1);
        Assert.All(links, l => Assert.True(l.Confidence < 1));
    }

    [Theory]
    [InlineData("OrderCreatedEvent", "ordercreated")]
    [InlineData("order-created", "ordercreated")]
    [InlineData("orders.order_created.v1", "ordercreated")]
    public void Loose_topic_names(string input, string expected) => Assert.Equal(expected, CrossRepositoryResolver.LooseTopic(input));
}

public class SecretScannerTests
{
    private readonly SecretScanner _scanner = new();
    private static readonly string FakeStripeKey = "sk_" + "live_" + "51HcRzKJ4b8x9Yz0123456789ab";

    [Fact]
    public void Redacts_known_token_formats_and_keeps_line_numbers()
    {
        // The Stripe-style key is assembled at runtime so repository secret scanners do not flag this fake fixture.
        var content = $$"""
            line one
            var aws = "AKIAIOSFODNN7EXAMPLE";
            const gh = 'ghp_aBcDeFgHiJkLmNoPqRsTuVwXyZ0123456789';
            -----BEGIN RSA PRIVATE KEY-----
            MIIEowIBAAKCAQEAx
            abcdef
            -----END RSA PRIVATE KEY-----
            "ConnectionStrings": { "Db": "Host=db;Database=app;Username=u;Password=SuperS3cret!" }
            stripe = "{{FakeStripeKey}}"
            last line
            """;
        var result = _scanner.Scan("appsettings.json", content);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", result.RedactedContent);
        Assert.DoesNotContain("ghp_aBcD", result.RedactedContent);
        Assert.DoesNotContain("MIIEowIBAAKCAQEAx", result.RedactedContent);
        Assert.DoesNotContain("SuperS3cret!", result.RedactedContent);
        Assert.DoesNotContain("sk_live_51Hc", result.RedactedContent);
        Assert.Contains("[REDACTED:aws-access-key]", result.RedactedContent);
        Assert.Contains("[REDACTED:connection-string-password]", result.RedactedContent);
        Assert.Contains("Host=db;Database=app", result.RedactedContent);
        Assert.Equal(content.Split('\n').Length, result.RedactedContent.Split('\n').Length);
        Assert.Equal("last line", result.RedactedContent.Split('\n')[^1]);
        Assert.Contains(result.Findings, f => f.Rule == "aws-access-key" && f.Line == 2);
        Assert.Contains(result.Findings, f => f.Rule == "github-token" && f.Line == 3);
        Assert.Contains(result.Findings, f => f.Rule == "private-key" && f.Line == 4);
        Assert.All(result.Findings, f => Assert.DoesNotContain("SuperS3cret", f.Preview));
    }

    [Fact]
    public void Generic_assignments_require_high_entropy_values()
    {
        var r = _scanner.Scan("config.ts", """
            const apiKey = "Zx8Qp2Lm9Rt4Vb7Nc1Kd";
            const password = "${DB_PASSWORD}";
            const secretHeader = "X-Colony-Secret";
            var password = request.Password;
            """);
        Assert.DoesNotContain("Zx8Qp2Lm9Rt4Vb7Nc1Kd", r.RedactedContent);
        Assert.Contains("${DB_PASSWORD}", r.RedactedContent);
        Assert.Contains("X-Colony-Secret", r.RedactedContent);
        Assert.Contains("request.Password", r.RedactedContent);
        Assert.Single(r.Findings);
    }

    [Theory]
    [InlineData(".env", true)]
    [InlineData("config/.env.production", true)]
    [InlineData(".env.example", false)]
    [InlineData("certs/server.pem", true)]
    [InlineData("keys/id_rsa", true)]
    [InlineData("keys/id_rsa.pub", false)]
    [InlineData("secrets.json", true)]
    [InlineData("gcp/service-account-prod.json", true)]
    [InlineData("infra/terraform.tfstate", true)]
    [InlineData("src/Secrets/SecretService.cs", false)]
    [InlineData("appsettings.Production.json", false)]
    public void Sensitive_files(string path, bool expected) => Assert.Equal(expected, _scanner.IsSensitiveFile(path));
}

public class GlobAndDetectionTests
{
    [Theory]
    [InlineData("node_modules/react/index.js", "**/node_modules/**", true)]
    [InlineData("web/node_modules/react/index.js", "**/node_modules/**", true)]
    [InlineData("src/bin/Debug/app.dll", "**/bin/**", true)]
    [InlineData("src/binary/x.cs", "**/bin/**", false)]
    [InlineData("dist/app.min.js", "**/*.min.js", true)]
    [InlineData("app.min.js", "*.min.js", true)]
    [InlineData("deep/dir/app.min.js", "*.min.js", true)]
    [InlineData("src/a.cs", "src/*.cs", true)]
    [InlineData("src/x/a.cs", "src/*.cs", false)]
    [InlineData("src/x/a.cs", "src/**/*.cs", true)]
    [InlineData("src/a.cs", "src/**/*.cs", true)]
    [InlineData("src/a1.ts", "src/a?.ts", true)]
    [InlineData("docs/readme.md", "**/*.{md,txt}", true)]
    [InlineData("package-lock.json", "**/package-lock.json", true)]
    public void Glob_matching(string path, string pattern, bool expected) => Assert.Equal(expected, GlobMatcher.IsMatch(path, pattern));

    [Fact]
    public void Default_policy_excludes_dependencies_but_keeps_source()
    {
        var policy = new IndexingPolicy();
        Assert.True(GlobMatcher.IsIncluded("src/Orders.Api/Program.cs", policy));
        Assert.False(GlobMatcher.IsIncluded("web/node_modules/axios/index.js", policy));
        Assert.False(GlobMatcher.IsIncluded("src/Orders.Api/obj/project.assets.json", policy));
        Assert.False(GlobMatcher.IsIncluded("web/package-lock.json", policy));
        policy.IncludeGlobs = ["src/**"];
        Assert.False(GlobMatcher.IsIncluded("docs/readme.md", policy));
    }

    [Theory]
    [InlineData("src/Program.cs", "csharp")]
    [InlineData("web/App.tsx", "typescript")]
    [InlineData("Dockerfile", "dockerfile")]
    [InlineData("deploy/api.Dockerfile", "dockerfile")]
    [InlineData("go.mod", "gomod")]
    [InlineData("requirements-dev.txt", "pip-requirements")]
    [InlineData("logo.png", null)]
    [InlineData("package-lock.json", null)]
    [InlineData("dist/app.min.js", null)]
    public void Language_detection(string path, string? expected) => Assert.Equal(expected, new LanguageDetector().Detect(path));

    [Fact]
    public void Binary_sniffing() => Assert.True(LanguageDetector.LooksBinary([0x89, 0x50, 0x4E, 0x47, 0x00, 0x01]));

    [Fact]
    public void Git_auth_headers_per_provider()
    {
        static string Decode(string h) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(h["Authorization: Basic ".Length..]));
        Assert.Equal("x-access-token:tok", Decode(GitService.AuthHeader(RepositoryProvider.GitHub, "https://github.com/a/b.git", "tok")!));
        Assert.Equal(":pat", Decode(GitService.AuthHeader(RepositoryProvider.AzureDevOps, "https://dev.azure.com/o/p/_git/r", "pat")!));
        Assert.Equal("oauth2:tok", Decode(GitService.AuthHeader(RepositoryProvider.Git, "https://gitlab.com/a/b.git", "tok")!));
        Assert.Null(GitService.AuthHeader(RepositoryProvider.Git, "git@github.com:a/b.git", "tok"));
        Assert.Equal("fatal: could not read from https://***@github.com (token ***)",
            GitService.Redact("fatal: could not read from https://user:pw@github.com (token s3cr3t)", ["s3cr3t"], null));
    }

    [Fact]
    public void MiniYaml_handles_nested_maps_sequences_and_flow_collections()
    {
        var doc = MiniYaml.Parse("""
            a:
              b: 1
              list:
                - x
                - name: y
                  value: "z # not a comment"
              flow: [p, "q", r]
            # comment
            c: >
              folded
              text
            """)!;
        Assert.Equal("1", doc["a"]!["b"]!.Scalar);
        Assert.Equal("x", doc["a"]!["list"]!.Seq![0].Scalar);
        Assert.Equal("z # not a comment", doc["a"]!["list"]!.Seq![1]["value"]!.Scalar);
        Assert.Equal(["p", "q", "r"], doc["a"]!["flow"]!.Strings.ToArray());
        Assert.Equal("folded text", doc["c"]!.Scalar);
    }
}
