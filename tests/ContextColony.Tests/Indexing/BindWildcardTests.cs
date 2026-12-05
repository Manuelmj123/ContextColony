using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;

namespace ContextColony.Tests.Indexing;

/// <summary>Regression: ASPNETCORE_URLS=http://+:8080 in a Dockerfile produced a bogus "service:+" graph node.</summary>
public class BindWildcardTests
{
    [Fact]
    public void Dockerfile_listen_wildcards_do_not_create_service_nodes()
    {
        var doc = new SourceDocument("Dockerfile", "dockerfile",
            "FROM mcr.microsoft.com/dotnet/aspnet:10.0\nENV ASPNETCORE_URLS=http://+:8080\nENV OTHER=http://*:9090\nEXPOSE 8080\nENTRYPOINT [\"dotnet\",\"App.dll\"]\n");
        var result = AnalyzerTestKit.Pipeline.Analyze(doc);
        Assert.DoesNotContain(result.Facts, f =>
            f.TargetKind is GraphNodeKind.Service or GraphNodeKind.ExternalService && f.TargetName is "+" or "*");
    }
}
