using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Indexing.Analysis;

namespace ContextColony.Tests.Indexing;

/// <summary>False cross-repository links seen when indexing real application code (not the demo ecosystem).</summary>
public class FalsePositiveRegressionTests
{
    [Theory]
    [InlineData("Call list")]
    [InlineData("CALL LIST")]
    [InlineData("CALL ROW for the crew")]
    [InlineData("Execute payment now")]
    public void Ui_copy_is_not_a_stored_procedure_call(string text)
    {
        Assert.False(AnalysisKit.LooksLikeSql(text));
        Assert.DoesNotContain(AnalysisKit.ExtractSql(text), r => r.Kind == GraphEdgeKind.Calls);
    }

    [Theory]
    [InlineData("EXEC dbo.SpOrders_Get @CompanyId", "sporders_get")]
    [InlineData("exec SpOrders_Get", "sporders_get")]
    [InlineData("CALL archive_orders(?)", "archive_orders")]
    [InlineData("call archive_orders ()", "archive_orders")]
    public void Real_procedure_calls_are_still_found(string sql, string procedure)
    {
        Assert.True(AnalysisKit.LooksLikeSql(sql));
        Assert.Contains(AnalysisKit.ExtractSql(sql), r => r.Kind == GraphEdgeKind.Calls && r.Name.EndsWith(procedure, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Javascript_button_label_does_not_create_a_procedure_node()
    {
        var r = AnalyzerTestKit.Analyze("src/components/cards/OperatorCards.js", "export const card = { title: 'Call list', action: 'CALL ROW' };\n");
        Assert.DoesNotContain(r.Facts, f => f.TargetKey.StartsWith("sproc:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MyShop/wwwroot/lib/js/signalr/package.json")]
    [InlineData("MyShop/wwwroot/js/signalr/package.json")]
    [InlineData("web/public/vendor-widget/package.json")]
    [InlineData("third_party/chart/package.json")]
    public void Vendored_package_json_does_not_claim_the_package(string path)
    {
        const string manifest = """{ "name": "@microsoft/signalr", "version": "8.0.0", "dependencies": { "eventsource": "^2.0.2" } }""";
        var r = AnalyzerTestKit.Analyze(path, manifest);
        Assert.Empty(r.ProfileHints.ProvidesPackages);
        Assert.Empty(r.Facts(GraphEdgeKind.DependsOn));
    }

    [Fact]
    public void Repository_own_package_json_still_provides_its_package()
    {
        var r = AnalyzerTestKit.Analyze("packages/client/package.json", """{ "name": "@acme/client", "version": "1.0.0" }""");
        Assert.Contains("npm:@acme/client", r.ProfileHints.ProvidesPackages);
    }
}
