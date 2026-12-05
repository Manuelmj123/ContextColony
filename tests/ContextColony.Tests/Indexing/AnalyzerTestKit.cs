using ContextColony.Application.Indexing;
using ContextColony.Domain.Enums;
using ContextColony.Infrastructure.Indexing.Analysis;
using ContextColony.Infrastructure.Indexing.Files;
using Microsoft.Extensions.Logging.Abstractions;

namespace ContextColony.Tests.Indexing;

internal static class AnalyzerTestKit
{
    private static readonly LanguageDetector Detector = new();

    public static readonly AnalysisPipeline Pipeline = new(
    [
        new CSharpAnalyzer(), new TypeScriptAnalyzer(), new PythonAnalyzer(), new GoAnalyzer(), new JvmAnalyzer(), new SqlAnalyzer(), new MarkdownAnalyzer(),
        new PackageJsonAnalyzer(), new DotNetProjectAnalyzer(), new PythonManifestAnalyzer(), new GoModAnalyzer(), new JvmBuildAnalyzer(), new DockerfileAnalyzer(),
        new DockerComposeAnalyzer(), new AppConfigAnalyzer(), new OpenApiAnalyzer(), new AsyncApiAnalyzer(), new CiPipelineAnalyzer(), new InfrastructureAnalyzer(),
        new ProtoAnalyzer(), new GenericAnalyzer(),
    ], NullLogger<AnalysisPipeline>.Instance);

    public static AnalysisResult Analyze(string path, string content)
    {
        var language = Detector.Detect(path) ?? throw new InvalidOperationException($"No language for {path}");
        return Pipeline.Analyze(new SourceDocument(path, language, content.Replace("\r\n", "\n")));
    }

    public static IEnumerable<GraphFact> Facts(this AnalysisResult r, GraphEdgeKind kind) => r.Facts.Where(f => f.Edge == kind);

    public static IReadOnlyList<string> Keys(this AnalysisResult r, GraphEdgeKind kind) => r.Facts(kind).Select(f => f.TargetKey).Distinct().ToList();

    public static IEnumerable<ExtractedSymbol> Endpoints(this AnalysisResult r) => r.Symbols.Where(s => s.Kind == SymbolKind.Endpoint);
}
