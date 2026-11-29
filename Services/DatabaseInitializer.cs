using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Applies EF Core migrations and ensures a default business tenant when PostgreSQL is configured.</summary>
public static class DatabaseInitializer
{
    public static async Task<bool> InitializeIfConfiguredAsync(
        IServiceProvider services,
        IConfiguration configuration,
        ILogger logger,
        TaxCondition? legacyTaxCondition = null,
        CancellationToken cancellationToken = default)
    {
        if (!PostgresConnectionResolver.IsConfigured(configuration))
        {
            logger.LogInformation("PostgreSQL is not configured (ConnectionStrings:Default or DATABASE_URL). Running in transitional JSON persistence mode.");
            return false;
        }

        _ = PostgresConnectionResolver.RequireConnectionString(configuration);

        var dbFactory = services.GetRequiredService<IDbContextFactory<GastroDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await db.Database.MigrateAsync(cancellationToken);
        }

        var tenantService = services.GetRequiredService<TenantService>();
        var defaultBusiness = await tenantService.EnsureDefaultBusinessAsync(legacyTaxCondition, cancellationToken);
        logger.LogInformation("PostgreSQL schema verified. Active default business slug: {Slug} (Id: {BusinessId}).", defaultBusiness.Slug, defaultBusiness.Id);

        return true;
    }
}
