using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Applies EF Core migrations and ensures a default business and owner exist when PostgreSQL is configured.</summary>
public static class DatabaseInitializer
{
    public static Task<bool> InitializeIfConfiguredAsync(
        IServiceProvider services,
        IConfiguration configuration,
        ILogger logger,
        TaxCondition? legacyTaxCondition = null,
        CancellationToken cancellationToken = default)
        => InitializeIfConfiguredAsync(
            services,
            configuration,
            logger,
            storage: null,
            legacyTaxCondition,
            legacyDataFilePath: null,
            cancellationToken);

    public static async Task<bool> InitializeIfConfiguredAsync(
        IServiceProvider services,
        IConfiguration configuration,
        ILogger logger,
        DataStorageService? storage,
        TaxCondition? legacyTaxCondition = null,
        string? legacyDataFilePath = null,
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
        var mainBranch = defaultBusiness.Branches.FirstOrDefault(b => b.IsMain)
            ?? (await tenantService.GetBranchesAsync(defaultBusiness.Id, cancellationToken)).First();

        var tenantUserService = services.GetRequiredService<TenantUserService>();
        var defaultOwner = await tenantUserService.EnsureDefaultOwnerAsync(defaultBusiness.Id, cancellationToken);

        var workspaceStorage = storage ?? services.GetService<DataStorageService>();
        if (workspaceStorage is { IsPostgresBacked: true })
        {
            var bridge = services.GetRequiredService<PostgresWorkspaceBridge>();
            var resolvedLegacyPath = legacyDataFilePath ?? (File.Exists("data.json") ? "data.json" : null);
            await bridge.InitializeWorkspaceAsync(
                workspaceStorage,
                defaultBusiness.Id,
                mainBranch.Id,
                resolvedLegacyPath,
                cancellationToken);

            var registry = services.GetService<TenantWorkspaceRegistry>();
            registry?.RegisterInitializedWorkspace(defaultBusiness.Id, mainBranch.Id, workspaceStorage);
        }

        logger.LogInformation(
            "PostgreSQL schema verified. Active default business slug: {Slug} (Id: {BusinessId}), default user: {Username}.",
            defaultBusiness.Slug,
            defaultBusiness.Id,
            defaultOwner.Username);

        return true;
    }
}
