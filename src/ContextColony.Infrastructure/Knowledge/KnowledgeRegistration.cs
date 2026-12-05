using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ContextColony.Infrastructure.Knowledge;

// OWNER: knowledge agent.
public static class KnowledgeRegistration
{
    public static IServiceCollection AddColonyKnowledge(this IServiceCollection services, IConfiguration configuration)
    {
        return services;
    }

    public static IServiceCollection AddKnowledgeWorkers(this IServiceCollection services, IConfiguration configuration)
    {
        return services;
    }
}
