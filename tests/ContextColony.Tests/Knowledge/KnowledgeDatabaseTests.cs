using ContextColony.Application.Abstractions;
using ContextColony.Application.Contracts;
using ContextColony.Application.Indexing;
using ContextColony.Application.Knowledge;
using ContextColony.Domain.Entities;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure;
using ContextColony.Infrastructure.AI;
using ContextColony.Infrastructure.Knowledge;
using ContextColony.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pgvector;
using Xunit.Abstractions;

namespace ContextColony.Tests.Knowledge;

/// <summary>Skips (passes vacuously) unless COLONY_TEST_DB holds a connection string to a Postgres database with pgvector (the test applies migrations).</summary>
public sealed class DbFactAttribute : FactAttribute
{
    public DbFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COLONY_TEST_DB")))
            Skip = "Set COLONY_TEST_DB to a Postgres connection string (pgvector image; the test applies migrations) to run.";
    }
}

/// <summary>
/// End-to-end checks of the knowledge engine against real Postgres: every raw SQL statement (pgvector, full-text,
/// trigram, rank-boost UPDATE, gap upsert, retention) runs at least once. Seeds an isolated workspace with two
/// repositories linked by an event and an HTTP call, and deletes everything it created afterwards.
/// </summary>
public sealed class KnowledgeDatabaseTests(ITestOutputHelper output)
{
    [DbFact]
    public async Task Knowledge_engine_end_to_end()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Colony"] = Environment.GetEnvironmentVariable("COLONY_TEST_DB"),
        }).Build();
        var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(config);
        services.AddColonyInfrastructure(config);
        await using var sp = services.BuildServiceProvider();

        // Bring the schema up to date so the test also runs against a fresh, empty database (as in CI).
        await using (var migrateScope = sp.CreateAsyncScope())
            await migrateScope.ServiceProvider.GetRequiredService<ColonyDbContext>().Database.MigrateAsync();

        var wsId = Guid.NewGuid();
        try
        {
            var (orders, billing) = await SeedAsync(sp, wsId);
            var system = ActorContext.System(wsId);
            var agent = new ActorContext(ActorType.Agent, "test-agent", wsId, Scopes: AgentScopes.Read | AgentScopes.Contribute);

            // ---- extraction
            await using (var s = sp.CreateAsyncScope())
            {
                var extraction = s.ServiceProvider.GetRequiredService<IKnowledgeExtractionService>();
                var n1 = await extraction.ExtractForRepositoryAsync(orders.Id);
                var n2 = await extraction.ExtractForRepositoryAsync(billing.Id);
                output.WriteLine($"extracted orders={n1} billing={n2}");
                Assert.True(n1 >= 3);
                Assert.Equal(0, await extraction.ExtractForRepositoryAsync(orders.Id)); // idempotent

                var learned = await extraction.LearnFromCommitsAsync(billing.Id,
                [
                    new CommitInfo("a1b2c3d4e5f6a7b8c9d0", "dev", DateTimeOffset.UtcNow.AddDays(-2),
                        "fix(billing): retry declined charges with exponential backoff", "Charges declined with soft errors are retried three times because the gateway is flaky.", false, ["src/Billing/ChargeService.cs"]),
                    new CommitInfo("ffff000011112222", "dependabot[bot]", DateTimeOffset.UtcNow, "Bump Npgsql from 8 to 9", "", false, ["Billing.csproj"]),
                ]);
                Assert.Equal(1, learned);
            }

            // ---- retrieval
            await using (var s = sp.CreateAsyncScope())
            {
                var retrieval = s.ServiceProvider.GetRequiredService<IRetrievalService>();
                var code = await retrieval.SearchCodeAsync(new SearchScope(wsId), new CodeSearchRequest("order created event publisher"));
                output.WriteLine("code: " + string.Join(", ", code.Select(c => $"{c.Name}={c.Score:0.00}[{string.Join('/', c.MatchReasons)}]")));
                Assert.Contains(code.Take(3), c => c.Name.Contains("OrderCreated"));

                var fuzzy = await retrieval.SearchCodeAsync(new SearchScope(wsId), new CodeSearchRequest("OrderCreatdEvent")); // typo → trigram
                Assert.NotEmpty(fuzzy);

                var know = await retrieval.SearchKnowledgeAsync(new SearchScope(wsId), new KnowledgeSearchRequest("billing API endpoints"));
                output.WriteLine("knowledge: " + string.Join(", ", know.Select(k => $"{k.Knowledge.Title}={k.Score:0.00}")));
                Assert.NotEmpty(know);

                var nonsense = await retrieval.SearchKnowledgeAsync(new SearchScope(wsId), new KnowledgeSearchRequest("how are quantum flux capacitors calibrated"));
                output.WriteLine("nonsense best: " + (nonsense.Count == 0 ? "none" : $"{nonsense[0].Knowledge.Title}={nonsense[0].Score:0.00}"));
                Assert.True(nonsense.Count == 0 || nonsense[0].Score < TaskContextService.WeakResultThreshold);
            }

            // ---- task context, impact, query services
            await using (var s = sp.CreateAsyncScope())
            {
                var ctx = await s.ServiceProvider.GetRequiredService<ITaskContextService>()
                    .GetTaskContextAsync(agent, new TaskContextRequest("Add a discount field to the OrderCreated event and handle it in billing", MaxTokens: 3000));
                output.WriteLine(ctx.Markdown);
                Assert.Contains(ctx.AffectedRepositories, r => r.Name == "orders");
                Assert.NotEmpty(ctx.RelevantCode);
                Assert.True(ctx.EstimatedTokens <= 3300);

                var impact = await s.ServiceProvider.GetRequiredService<IImpactAnalysisService>().AnalyzeAsync(agent, new ImpactRequest("OrderCreated"));
                output.WriteLine($"impact risk={impact.RiskLevel} repos={string.Join(",", impact.AffectedRepositories.Select(r => r.Name))}");
                Assert.Contains(impact.AffectedRepositories, r => r.Name == "billing");

                var q = s.ServiceProvider.GetRequiredService<IKnowledgeQueryService>();
                var rels = await q.GetRelationshipsAsync(agent, null);
                Assert.Contains(rels, r => r.SourceRepositoryName == "billing" && r.TargetRepositoryName == "orders");
                Assert.NotNull(await q.GetSystemOverviewAsync(agent));
                Assert.NotNull(await q.GetRepositoryContextAsync(agent, "orders"));
                var api = await q.GetApiContractAsync(agent, "POST /api/orders", null);
                Assert.NotNull(api);
                Assert.NotNull(await q.GetDependenciesAsync(agent, "billing"));
                Assert.NotEmpty((await q.ListKnowledgeAsync(system, "catalog", null, null, null, 1, 20)).Items);
                Assert.NotEmpty((await q.GetGraphAsync(system, new GraphQuery())).Nodes);
            }

            // ---- learning: propose, duplicate, feedback, retrieval recording, stats
            Guid proposedId;
            await using (var s = sp.CreateAsyncScope())
            {
                var learning = s.ServiceProvider.GetRequiredService<ILearningService>();
                var req = new ProposeKnowledgeRequest(KnowledgeType.BusinessRule, "Billing ignores orders with zero total",
                    "OrderCreated events with total 0 are acknowledged without creating an invoice.", ["billing"], "billing",
                    [new EvidenceInput("billing", "src/Billing/OrderCreatedHandler.cs", 3, 8)], 0.8);
                var r1 = await learning.ProposeAsync(agent, req);
                output.WriteLine($"propose → {r1.Status}: {r1.Message}");
                Assert.Equal(KnowledgeStatus.Active, r1.Status); // verified evidence → auto-accepted
                proposedId = r1.Id;
                var r2 = await learning.ProposeAsync(agent, req);
                Assert.Equal(r1.Id, r2.DuplicateOfId ?? r2.Id);

                await learning.RecordFeedbackAsync(agent, new FeedbackRequest(r1.Id, null, true, "spot on"));
                await learning.RecordRetrievalAsync(wsId, "how are quantum flux capacitors calibrated", [], 0.05);
                Assert.NotEmpty(await learning.ListGapsAsync(system));
                var stats = await learning.GetStatsAsync(system, 30);
                Assert.True(stats.ActiveEntries > 0);
                Assert.NotEmpty(await learning.GetTimelineAsync(system, 20));

                var conflict = await learning.ReportConflictAsync(agent, new ConflictReportRequest(r1.Id, ConflictKind.Incorrect, "Zero-total orders do get an invoice now."));
                Assert.NotEmpty(await learning.ListConflictsAsync(system, ConflictStatus.Open));
                await learning.ResolveConflictAsync(system, conflict.Id, new ResolveConflictRequest("verified in code", "keep-entry"));
            }

            // ---- consolidation & re-evaluation (pgvector self-join, rank-boost UPDATE, retention)
            await using (var s = sp.CreateAsyncScope())
            {
                var db = s.ServiceProvider.GetRequiredService<ColonyDbContext>();
                var file = await db.SourceFiles.FirstAsync(f => f.RepositoryId == billing.Id && f.Path == "src/Billing/OrderCreatedHandler.cs");
                db.SourceFiles.Remove(file); // simulate deletion on re-index
                await db.SaveChangesAsync();

                var consolidation = s.ServiceProvider.GetRequiredService<IConsolidationService>();
                var result = await consolidation.ConsolidateAsync(wsId);
                output.WriteLine($"consolidate: {System.Text.Json.JsonSerializer.Serialize(result)}");
                var entry = await db.KnowledgeEntries.AsNoTracking().FirstAsync(e => e.Id == proposedId);
                Assert.Equal(KnowledgeStatus.Outdated, entry.Status); // its only evidence file was deleted
                Assert.True(entry.RankBoost > 1.0); // useful feedback raised it
                Assert.True(result.GapsDetected >= 1); // the unanswerable question stays an open gap
            }
        }
        finally
        {
            await CleanupAsync(sp.GetRequiredService<NpgsqlDataSource>(), wsId);
        }
    }

    private static async Task<(Repository Orders, Repository Billing)> SeedAsync(IServiceProvider sp, Guid wsId)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ColonyDbContext>();
        db.Workspaces.Add(new Workspace { Id = wsId, Name = "knowledge-test", Slug = "knowledge-test-" + wsId.ToString("N")[..8] });
        var orders = new Repository
        {
            WorkspaceId = wsId, Name = "orders", Source = "local", Status = RepositoryStatus.Ready, LastIndexedCommit = "1111111111111111", FileCount = 3, SymbolCount = 4,
            Profile = new RepositoryProfile { Purpose = "Order management service", Languages = new() { ["csharp"] = 3 }, Frameworks = ["aspnetcore"], EndpointCount = 1 },
        };
        var billing = new Repository
        {
            WorkspaceId = wsId, Name = "billing", Source = "local", Status = RepositoryStatus.Ready, LastIndexedCommit = "2222222222222222", FileCount = 3, SymbolCount = 3,
            Profile = new RepositoryProfile { Purpose = "Invoicing and payments", Languages = new() { ["csharp"] = 3 }, Packages = ["Stripe.net"] },
        };
        db.Repositories.AddRange(orders, billing);

        SourceFile F(Repository r, string path, int lines) => new()
        {
            WorkspaceId = wsId, RepositoryId = r.Id, Path = path, Language = path.EndsWith(".md") ? "markdown" : "csharp",
            ContentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path))).ToLowerInvariant(),
            LineCount = lines, CommitSha = r.LastIndexedCommit!, SizeBytes = lines * 40,
        };
        var fOrdersApi = F(orders, "src/Orders/OrdersController.cs", 60);
        var fOrdersEvt = F(orders, "src/Orders/OrderCreatedEvent.cs", 20);
        var fOrdersReadme = F(orders, "README.md", 30);
        var fBillHandler = F(billing, "src/Billing/OrderCreatedHandler.cs", 40);
        var fBillCharge = F(billing, "src/Billing/ChargeService.cs", 80);
        var fBillClient = F(billing, "src/Billing/OrdersClient.cs", 30);
        db.SourceFiles.AddRange(fOrdersApi, fOrdersEvt, fOrdersReadme, fBillHandler, fBillCharge, fBillClient);

        CodeSymbol S(Repository r, SourceFile f, SymbolKind kind, string name, string content, int start, Dictionary<string, string>? meta = null)
        {
            var emb = HashEmbedder.Embed($"{name} {f.Path} {content}", BuiltinEmbeddingProvider.DefaultDimensions);
            return new CodeSymbol
            {
                WorkspaceId = wsId, RepositoryId = r.Id, FileId = f.Id, FilePath = f.Path, Language = f.Language, Kind = kind, Name = name,
                FullyQualifiedName = kind == SymbolKind.Section ? $"{f.Path}#{name.ToLowerInvariant().Replace(' ', '-')}" : $"{r.Name}.{name}",
                StartLine = start, EndLine = start + 10, Content = content, CommitSha = r.LastIndexedCommit!, Metadata = meta ?? [],
                Embedding = new Vector(emb), EmbeddingModel = AiProviderNames.BuiltinModel,
            };
        }
        db.CodeSymbols.AddRange(
            S(orders, fOrdersApi, SymbolKind.Endpoint, "CreateOrder", "[HttpPost(\"/api/orders\")] public async Task<IActionResult> CreateOrder(CreateOrderRequest req) { await bus.Publish(new OrderCreatedEvent(...)); }", 12,
                new() { ["method"] = "POST", ["route"] = "/api/orders", ["handler"] = "OrdersController.CreateOrder", ["requestTypes"] = "CreateOrderRequest" }),
            S(orders, fOrdersEvt, SymbolKind.Record, "OrderCreatedEvent", "public record OrderCreatedEvent(Guid OrderId, decimal Total, string Currency);", 3),
            S(orders, fOrdersEvt, SymbolKind.Class, "OrderCreatedEventPublisher", "public class OrderCreatedEventPublisher { public Task PublishAsync(OrderCreatedEvent e) => bus.Publish(\"order-created\", e); }", 8),
            S(orders, fOrdersReadme, SymbolKind.Section, "Orders", "# Orders\nThe orders service accepts orders and publishes OrderCreated events.", 1, new() { ["doc"] = "readme", ["headingPath"] = "Orders" }),
            S(billing, fBillHandler, SymbolKind.Class, "OrderCreatedHandler", "public class OrderCreatedHandler : IConsumer<OrderCreatedEvent> { public Task Consume(OrderCreatedEvent e) { if (e.Total == 0) return Task.CompletedTask; return invoices.CreateAsync(e); } }", 3),
            S(billing, fBillCharge, SymbolKind.Class, "ChargeService", "public class ChargeService { public Task ChargeAsync(Invoice invoice) => stripe.Charges.CreateAsync(...); }", 5),
            S(billing, fBillClient, SymbolKind.Class, "OrdersClient", "public class OrdersClient { public Task<Order> GetAsync(Guid id) => http.GetFromJsonAsync<Order>($\"/api/orders/{id}\"); }", 4));

        GraphNode N(GraphNodeKind kind, string key, string name, Guid? repo = null) => new() { WorkspaceId = wsId, Kind = kind, Key = key, Name = name, RepositoryId = repo };
        var nOrders = N(GraphNodeKind.Repository, $"repo:{orders.Id}", "orders", orders.Id);
        var nBilling = N(GraphNodeKind.Repository, $"repo:{billing.Id}", "billing", billing.Id);
        var nTopic = N(GraphNodeKind.Topic, "topic:order-created", "order-created");
        var nEndpoint = N(GraphNodeKind.Endpoint, "endpoint:POST /api/orders", "POST /api/orders", orders.Id);
        var nEndpointGet = N(GraphNodeKind.Endpoint, "endpoint:GET /api/orders/{id}", "GET /api/orders/{id}", orders.Id);
        var nStripe = N(GraphNodeKind.Package, "package:nuget:stripe.net", "Stripe.net");
        db.GraphNodes.AddRange(nOrders, nBilling, nTopic, nEndpoint, nEndpointGet, nStripe);
        GraphEdge E(GraphNode s, GraphNode t, GraphEdgeKind k, Repository by, string file, int line) => new()
        {
            WorkspaceId = wsId, SourceNodeId = s.Id, TargetNodeId = t.Id, Kind = k, ProducedByRepositoryId = by.Id, EvidenceFilePath = file, EvidenceLine = line,
        };
        db.GraphEdges.AddRange(
            E(nOrders, nTopic, GraphEdgeKind.Publishes, orders, fOrdersEvt.Path, 8),
            E(nOrders, nEndpoint, GraphEdgeKind.Exposes, orders, fOrdersApi.Path, 12),
            E(nOrders, nEndpointGet, GraphEdgeKind.Exposes, orders, fOrdersApi.Path, 30),
            E(nBilling, nTopic, GraphEdgeKind.Subscribes, billing, fBillHandler.Path, 3),
            E(nBilling, nEndpointGet, GraphEdgeKind.Consumes, billing, fBillClient.Path, 4),
            E(nBilling, nStripe, GraphEdgeKind.DependsOn, billing, fBillCharge.Path, 1));
        await db.SaveChangesAsync();
        return (orders, billing);
    }

    private static async Task CleanupAsync(NpgsqlDataSource ds, Guid wsId)
    {
        string[] tables =
        [
            "knowledge_feedback", "knowledge_conflicts", "knowledge_gaps", "tool_invocations", "ai_usage", "audit_logs", "jobs",
            "graph_edges", "graph_nodes", "code_symbols", "source_files", "knowledge_entries", "repositories", "agents", "workspace_members", "credentials",
        ];
        foreach (var t in tables)
        {
            await using var cmd = ds.CreateCommand($"DELETE FROM {t} WHERE workspace_id = @ws");
            cmd.Parameters.AddWithValue("ws", wsId);
            await cmd.ExecuteNonQueryAsync();
        }
        await using var w = ds.CreateCommand("DELETE FROM workspaces WHERE id = @ws");
        w.Parameters.AddWithValue("ws", wsId);
        await w.ExecuteNonQueryAsync();
    }
}
