using GastroApp.Services;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Data;

/// <summary>Registers EF Core DbContextFactory, tenant services, and persistent auth session stores for Blazor Server.</summary>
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
        services.AddSingleton<TenantUserService>(sp => new TenantUserService(
            sp.GetRequiredService<IDbContextFactory<GastroDbContext>>(),
            sp.GetService<TenantWorkspaceRegistry>()));
        services.AddSingleton<TenantRegistrationService>(sp => new TenantRegistrationService(
            sp.GetRequiredService<IDbContextFactory<GastroDbContext>>(),
            sp.GetService<TenantWorkspaceRegistry>()));
        services.AddSingleton<PostgresCatalogAndPurchasingStore>();
        services.AddSingleton<PostgresSalesAndCashStore>();
        services.AddSingleton<PostgresWorkspaceBridge>();
        services.AddSingleton<PostgresPosCartStore>();
        services.AddSingleton<InMemoryPosCartStore>();
        services.AddSingleton<IPosCartStore>(sp =>
            PostgresConnectionResolver.IsConfigured(configuration)
                ? sp.GetRequiredService<PostgresPosCartStore>()
                : sp.GetRequiredService<InMemoryPosCartStore>());
        services.AddSingleton<PostgresAuthSessionStore>();
        services.AddSingleton<InMemoryAuthSessionStore>(sp =>
            new InMemoryAuthSessionStore(sp.GetRequiredService<DataStorageService>()));
        services.AddSingleton<IAuthSessionStore>(sp =>
            PostgresConnectionResolver.IsConfigured(configuration)
                ? sp.GetRequiredService<PostgresAuthSessionStore>()
                : sp.GetRequiredService<InMemoryAuthSessionStore>());

        if (PostgresConnectionResolver.IsConfigured(configuration))
        {
            services.AddSingleton(_ => DataStorageService.CreatePostgresBacked());
            services.AddSingleton<TenantWorkspaceRegistry>();
        }

        return services;
    }
}
