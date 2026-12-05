using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ContextColony.Infrastructure.AI;

// OWNER: knowledge agent.
public static class AiRegistration
{
    public static IServiceCollection AddColonyAi(this IServiceCollection services, IConfiguration configuration)
    {
        return services;
    }
}
