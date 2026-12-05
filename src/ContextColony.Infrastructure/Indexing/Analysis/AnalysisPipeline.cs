using ContextColony.Domain.Enums;
using ContextColony.Application.Indexing;
using Microsoft.Extensions.Logging;

namespace ContextColony.Infrastructure.Indexing.Analysis;

/// <summary>
/// Runs every registered <see cref="ILanguageAnalyzer"/> that claims a document and merges their results.
/// Several analyzers may apply to one file (e.g. <c>build.gradle.kts</c> is Kotlin code and a build manifest;
/// a YAML file may be both OpenAPI and Kubernetes). The <see cref="GenericAnalyzer"/> runs only when nothing
/// else produced a symbol, so every indexed file stays searchable. Analyzer failures are isolated: one bad
/// parser must never fail a repository index.
/// </summary>
public sealed class AnalysisPipeline(IEnumerable<ILanguageAnalyzer> analyzers, ILogger<AnalysisPipeline> logger)
{
    private readonly ILanguageAnalyzer[] _specific = analyzers.Where(a => a is not GenericAnalyzer).ToArray();
    private readonly ILanguageAnalyzer _fallback = analyzers.OfType<GenericAnalyzer>().FirstOrDefault() ?? new GenericAnalyzer();

    /// <summary>Text-ish languages that only get the generic chunker (no point chunking lock files or minified data).</summary>
    private static readonly HashSet<string> NoFallback = ["json", "xml", "svg", "css", "scss", "less", "text", "csv", "ini", "html"];

    public IReadOnlyList<string> AnalyzerNames => [.. _specific.Select(a => a.Name), _fallback.Name];

    public AnalysisResult Analyze(SourceDocument document)
    {
        var merged = new AnalysisResult();
        foreach (var analyzer in _specific)
        {
            bool applies;
            try { applies = analyzer.CanAnalyze(document); }
            catch (Exception ex) { logger.LogDebug(ex, "Analyzer {Analyzer} CanAnalyze failed for {Path}", analyzer.Name, document.Path); continue; }
            if (!applies) continue;
            try
            {
                var r = analyzer.Analyze(document);
                Merge(merged, r);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Analyzer {Analyzer} failed on {Path}: {Error}", analyzer.Name, document.Path, ex.Message);
            }
        }
        if (merged.Symbols.Count == 0 && (!NoFallback.Contains(document.Language) || document.Content.Length < 20_000))
        {
            try { Merge(merged, _fallback.Analyze(document)); }
            catch (Exception ex) { logger.LogWarning("Generic analyzer failed on {Path}: {Error}", document.Path, ex.Message); }
        }
        // keep 1-based, ordered line ranges
        for (var i = 0; i < merged.Symbols.Count; i++)
        {
            var s = merged.Symbols[i];
            if (s.StartLine < 1 || s.EndLine < s.StartLine)
                merged.Symbols[i] = s with { StartLine = Math.Max(1, s.StartLine), EndLine = Math.Max(Math.Max(1, s.StartLine), s.EndLine) };
        }
        return merged;
    }

    private static void Merge(AnalysisResult into, AnalysisResult from)
    {
        into.Symbols.AddRange(from.Symbols);
        into.Facts.AddRange(from.Facts.Where(f => !IsBindWildcardTarget(f)));
        ProfileMerge.Into(into.ProfileHints, from.ProfileHints);
    }

    /// <summary>
    /// Listen addresses such as <c>http://+:8080</c>, <c>http://*:80</c> or <c>0.0.0.0</c> are "bind to all interfaces",
    /// not dependencies on another service — drop them so they never become graph nodes.
    /// </summary>
    internal static bool IsBindWildcardTarget(GraphFact f) =>
        f.TargetKind is GraphNodeKind.Service or GraphNodeKind.ExternalService &&
        f.TargetName.Trim().Trim('[', ']') is "+" or "*" or "0.0.0.0" or "::" or "";
}

internal static class ProfileMerge
{
    public static void Into(Domain.Entities.RepositoryProfile target, Domain.Entities.RepositoryProfile source)
    {
        target.Summary ??= source.Summary;
        target.Purpose ??= source.Purpose;
        target.ArchitectureStyle ??= source.ArchitectureStyle;
        foreach (var (lang, n) in source.Languages) target.Languages[lang] = target.Languages.GetValueOrDefault(lang) + n;
        Union(target.Frameworks, source.Frameworks);
        Union(target.EntryPoints, source.EntryPoints);
        Union(target.ConfigFiles, source.ConfigFiles);
        Union(target.Packages, source.Packages);
        Union(target.ProvidesPackages, source.ProvidesPackages);
        Union(target.Databases, source.Databases);
        Union(target.ExternalIntegrations, source.ExternalIntegrations);
        Union(target.Readme, source.Readme);
        target.EndpointCount += source.EndpointCount;
        target.HasDockerfile |= source.HasDockerfile;
    }

    private static void Union(List<string> target, List<string> source)
    {
        foreach (var s in source)
            if (!string.IsNullOrWhiteSpace(s) && !target.Contains(s, StringComparer.OrdinalIgnoreCase)) target.Add(s);
    }
}
