using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ContextColony.Infrastructure.Indexing;

// OWNER: indexing agent.
public static class IndexingRegistration
{
    public static IServiceCollection AddColonyIndexing(this IServiceCollection services, IConfiguration configuration)
    {
        return services;
    }

    public static IServiceCollection AddIndexingWorkers(this IServiceCollection services, IConfiguration configuration)
    {
        return services;
    }
}
