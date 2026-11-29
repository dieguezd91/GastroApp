using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;

namespace GastroApp.Data;

/// <summary>Provides a design-time GastroDbContext for EF Core migration tooling without requiring a live server.</summary>
public class GastroDbContextDesignTimeFactory : IDesignTimeDbContextFactory<GastroDbContext>
{
    public GastroDbContext CreateDbContext(string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        var connectionString = PostgresConnectionResolver.ResolveConnectionString(configuration)
            ?? "Host=localhost;Port=5432;Database=gastroapp_design;Username=postgres";

        var options = new DbContextOptionsBuilder<GastroDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new GastroDbContext(options);
    }
}
