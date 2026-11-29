using GastroApp.Services;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Data;

/// <summary>Registers EF Core DbContextFactory and tenant services for Blazor Server.</summary>
public static class PersistenceServiceCollectionExtensions
{
    public static IServiceCollection AddGastroPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContextFactory<GastroDbContext>(options =>
        {
            var connectionString = PostgresConnectionResolver.ResolveConnectionString(configuration);
            if (connectionString is null)
            {
                options.UseNpgsql();
            }
            else
            {
                options.UseNpgsql(connectionString);
            }
        });

        services.AddSingleton<TenantService>();
        return services;
    }
}
