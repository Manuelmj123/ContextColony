using ContextColony.Application.Abstractions;
using ContextColony.Infrastructure.AI;
using ContextColony.Infrastructure.Events;
using ContextColony.Infrastructure.Indexing;
using ContextColony.Infrastructure.Knowledge;
using ContextColony.Infrastructure.Persistence;
using ContextColony.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ContextColony.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Everything except background workers. Used by Api, Worker and McpStdio hosts.</summary>
    public static IServiceCollection AddColonyInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var cs = configuration.GetConnectionString("Colony")
                 ?? throw new InvalidOperationException("ConnectionStrings:Colony is not configured.");

        var dsb = new NpgsqlDataSourceBuilder(cs);
        dsb.UseVector();
        dsb.EnableDynamicJson();
        var dataSource = dsb.Build();
        services.AddSingleton(dataSource);

        services.AddDbContext<ColonyDbContext>(o => o
            .UseNpgsql(dataSource, npgsql => { npgsql.UseVector(); npgsql.MigrationsHistoryTable("__ef_migrations_history"); })
            .UseSnakeCaseNamingConvention());
        services.AddScoped<IColonyDbContext>(sp => sp.GetRequiredService<ColonyDbContext>());

        services.AddDataProtection()
            .SetApplicationName("ContextColony")
            .PersistKeysToDbContext<ColonyDbContext>();
        services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
        services.AddScoped<IAuditLogger, AuditLogger>();

        services.AddColonyEvents(configuration);        // Events/EventsRegistration.cs   (owner: api agent)
        services.AddColonyAi(configuration);            // AI/AiRegistration.cs            (owner: knowledge agent)
        services.AddColonyKnowledge(configuration);     // Knowledge/KnowledgeRegistration.cs (owner: knowledge agent)
        services.AddColonyIndexing(configuration);      // Indexing/IndexingRegistration.cs   (owner: indexing agent)
        return services;
    }

    /// <summary>Background job runner + schedulers. Hosted by the Worker, and by the Api when Workers:Enabled=true.</summary>
    public static IServiceCollection AddColonyWorkers(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddIndexingWorkers(configuration);
        services.AddKnowledgeWorkers(configuration);
        return services;
    }

    /// <summary>Applies pending EF Core migrations (retrying while Postgres starts up).</summary>
    public static async Task MigrateColonyDatabaseAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("ContextColony.Migrations");
        var db = scope.ServiceProvider.GetRequiredService<ColonyDbContext>();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await db.Database.MigrateAsync(ct);
                // Types such as "vector" are created by the migration; make Npgsql reload them.
                var ds = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
                await using (var conn = await ds.OpenConnectionAsync(ct)) await conn.ReloadTypesAsync(ct);
                logger.LogInformation("Database migrations applied.");
                return;
            }
            catch (Exception ex) when (attempt < 30 && ex is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException)
            {
                logger.LogWarning("Database not ready (attempt {Attempt}): {Message}", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }
}
