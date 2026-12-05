using ContextColony.Application.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;

namespace ContextColony.Infrastructure.AI;

// OWNER: knowledge agent.
/// <summary>
/// AI layer registration. All AI services are singletons: they persist through raw SQL (NpgsqlDataSource)
/// rather than the scoped DbContext, so they are safe to use from hosted services and never flush a caller's
/// pending EF changes.
/// </summary>
public static class AiRegistration
{
    public static IServiceCollection AddColonyAi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpClient(AiProviderNames.HttpClient, c => c.DefaultRequestHeaders.UserAgent.ParseAdd("ContextColony/0.1"))
            .AddStandardResilienceHandler(o =>
            {
                // LLM calls can be slow: generous per-attempt timeout, retries (exponential backoff + jitter) on 429/5xx/timeouts.
                o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(120);
                o.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(300);
                o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(300);
                o.Retry.MaxRetryAttempts = 3;
            });

        services.AddSingleton<AiCredentialResolver>();
        services.AddSingleton<IAiSettingsStore, AiSettingsStore>();
        services.AddSingleton<AiRuntime>();

        services.AddSingleton<BuiltinEmbeddingProvider>();
        services.AddSingleton<OllamaProvider>();
        services.AddSingleton<AnthropicProvider>();
        services.AddSingleton<GeminiProvider>();
        foreach (var name in new[] { AiProviderNames.OpenAi, AiProviderNames.AzureOpenAi, AiProviderNames.OpenAiCompatible })
        {
            services.AddSingleton<IEmbeddingProvider>(sp => new OpenAiFamilyProvider(name, sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<AiCredentialResolver>()));
            services.AddSingleton<IChatProvider>(sp => new OpenAiFamilyProvider(name, sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<AiCredentialResolver>()));
        }
        services.AddSingleton<IEmbeddingProvider>(sp => sp.GetRequiredService<BuiltinEmbeddingProvider>());
        services.AddSingleton<IEmbeddingProvider>(sp => sp.GetRequiredService<OllamaProvider>());
        services.AddSingleton<IEmbeddingProvider>(sp => sp.GetRequiredService<GeminiProvider>());
        services.AddSingleton<IChatProvider>(sp => sp.GetRequiredService<OllamaProvider>());
        services.AddSingleton<IChatProvider>(sp => sp.GetRequiredService<AnthropicProvider>());
        services.AddSingleton<IChatProvider>(sp => sp.GetRequiredService<GeminiProvider>());
        services.AddSingleton<AiProviderRegistry>();

        services.AddSingleton<IEmbeddingService, EmbeddingService>();
        services.AddSingleton<IChatService, ChatService>();
        services.AddSingleton<IAiUsageService, AiUsageService>();
        return services;
    }
}
