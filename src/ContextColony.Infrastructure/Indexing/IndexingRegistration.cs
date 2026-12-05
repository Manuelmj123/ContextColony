using ContextColony.Application.Indexing;
using ContextColony.Infrastructure.Indexing.Analysis;
using ContextColony.Infrastructure.Indexing.Files;
using ContextColony.Infrastructure.Indexing.Git;
using ContextColony.Infrastructure.Indexing.Jobs;
using ContextColony.Infrastructure.Indexing.Pipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ContextColony.Infrastructure.Indexing;

// OWNER: indexing agent.
/// <summary>
/// DI for the indexing engine. Lifetimes: analyzers, detector, scanner and pipeline are pure → singletons;
/// anything touching <c>ColonyDbContext</c> is scoped; hosted services create their own scopes.
/// To add a language, implement <see cref="ILanguageAnalyzer"/> and register it here — the pipeline picks it up.
/// </summary>
public static class IndexingRegistration
{
    public static IServiceCollection AddColonyIndexing(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(GitStorageOptions.From(configuration));
        services.TryAddSingleton<ILanguageDetector, LanguageDetector>();
        services.TryAddSingleton<ISecretScanner, SecretScanner>();

        // analyzers (order is irrelevant; all applicable analyzers run)
        services.AddSingleton<ILanguageAnalyzer, CSharpAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, TypeScriptAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, PythonAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, GoAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, JvmAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, SqlAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, MarkdownAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, PackageJsonAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, DotNetProjectAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, PythonManifestAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, GoModAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, JvmBuildAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, DockerfileAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, DockerComposeAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, AppConfigAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, OpenApiAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, AsyncApiAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, CiPipelineAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, InfrastructureAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, ProtoAnalyzer>();
        services.AddSingleton<ILanguageAnalyzer, GenericAnalyzer>();
        services.TryAddSingleton<AnalysisPipeline>();

        services.TryAddScoped<IGitService, GitService>();
        services.TryAddSingleton<JobSignal>();
        services.TryAddScoped<IJobQueue, JobQueue>();
        services.TryAddScoped<IndexingEvents>();
        services.TryAddScoped<GraphWriter>();
        services.TryAddScoped<CrossRepositoryResolver>();
        services.TryAddScoped<ProfileBuilder>();
        services.TryAddScoped<EmbeddingIndexer>();
        services.TryAddScoped<RepositoryIndexer>();

        services.AddScoped<IJobHandler, FullIndexJobHandler>();
        services.AddScoped<IJobHandler, IncrementalIndexJobHandler>();
        services.AddScoped<IJobHandler, EmbedBackfillJobHandler>();
        return services;
    }

    public static IServiceCollection AddIndexingWorkers(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHostedService<JobRunnerService>();
        services.AddHostedService<RepositorySyncScheduler>();
        return services;
    }
}
