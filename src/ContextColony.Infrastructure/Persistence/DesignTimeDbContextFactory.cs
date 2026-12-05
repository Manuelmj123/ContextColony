using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace ContextColony.Infrastructure.Persistence;

/// <summary>Used only by `dotnet ef` tooling to create migrations.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<ColonyDbContext>
{
    public ColonyDbContext CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("COLONY_DESIGN_CONNECTION")
                 ?? "Host=localhost;Port=5432;Database=contextcolony;Username=colony;Password=colony";
        var options = new DbContextOptionsBuilder<ColonyDbContext>()
            .UseNpgsql(cs, o => { o.UseVector(); o.MigrationsHistoryTable("__ef_migrations_history"); })
            .UseSnakeCaseNamingConvention()
            .Options;
        return new ColonyDbContext(options);
    }
}
