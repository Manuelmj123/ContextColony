using ContextColony.Application.Indexing;
using ContextColony.Application.Knowledge;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ContextColony.Infrastructure.Knowledge;

// OWNER: knowledge agent.
/// <summary>
/// Knowledge engine registration. Everything touching <c>ColonyDbContext</c> is scoped; the job runner resolves the
/// <see cref="IJobHandler"/>s (Consolidate, Reevaluate, Summarize) per job scope.
/// </summary>
public static class KnowledgeRegistration
{
    public static IServiceCollection AddColonyKnowledge(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IContentSanitizer, ContentSanitizer>();
        services.AddScoped<KnowledgeWriter>();

        services.AddScoped<RetrievalService>();
        services.AddScoped<IRetrievalService>(sp => sp.GetRequiredService<RetrievalService>());
        services.AddScoped<KnowledgeQueryService>();
        services.AddScoped<IKnowledgeQueryService>(sp => sp.GetRequiredService<KnowledgeQueryService>());
        services.AddScoped<ITaskContextService, TaskContextService>();
        services.AddScoped<IImpactAnalysisService, ImpactAnalysisService>();

        services.AddScoped<ILearningService, LearningService>();
        services.AddScoped<IKnowledgeExtractionService, KnowledgeExtractionService>();
        services.AddScoped<ConsolidationService>();
        services.AddScoped<IConsolidationService>(sp => sp.GetRequiredService<ConsolidationService>());

        services.AddScoped<IJobHandler, ConsolidateJobHandler>();
        services.AddScoped<IJobHandler, ReevaluateJobHandler>();
        services.AddScoped<IJobHandler, SummarizeJobHandler>();
        return services;
    }

    public static IServiceCollection AddKnowledgeWorkers(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHostedService<ConsolidationScheduler>();
        return services;
    }
}
