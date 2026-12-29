using GastroApp.Services;

namespace GastroApp.Data;

/// <summary>
/// Registers application domain, auth, and plan services. All tenant-facing domain services are
/// Scoped to the Blazor circuit and resolve their active workspace through <see cref="ITenantStorageAccessor"/>.
/// </summary>
public static class DomainServiceCollectionExtensions
{
    public static IServiceCollection AddGastroDomainServices(this IServiceCollection services)
    {
        services.AddSingleton<DataStorageService>();

        services.AddScoped<AuthService>(sp => new AuthService(
            sp.GetRequiredService<DataStorageService>(),
            sp.GetService<IAuthSessionStore>(),
            sp.GetService<IHttpContextAccessor>()));
        services.AddScoped<PlanAccessService>();
        services.AddScoped<BillingService>(sp => new BillingService(
            sp.GetRequiredService<AuthService>(),
            sp.GetService<BillingSubscriptionService>(),
            sp.GetService<DemoModeService>()));
        services.AddScoped<TeamService>(sp => new TeamService(
            sp.GetRequiredService<AuthService>(),
            sp.GetRequiredService<PlanAccessService>(),
            sp.GetService<TenantUserService>(),
            sp.GetService<IAuthSessionStore>(),
            sp.GetService<DemoModeService>()));

        services.AddScoped<ITenantStorageAccessor>(sp => new TenantStorageAccessor(
            sp.GetRequiredService<AuthService>(),
            sp.GetRequiredService<DataStorageService>(),
            sp.GetService<TenantWorkspaceRegistry>(),
            sp.GetRequiredService<PlanAccessService>()));

        services.AddScoped<ProductService>(sp => new ProductService(sp.GetRequiredService<ITenantStorageAccessor>()));
        services.AddScoped<ProductCategoryService>(sp => new ProductCategoryService(sp.GetRequiredService<ITenantStorageAccessor>()));
        services.AddScoped<SupplierService>(sp => new SupplierService(sp.GetRequiredService<ITenantStorageAccessor>()));
        services.AddScoped<IngredientService>(sp => new IngredientService(sp.GetRequiredService<ITenantStorageAccessor>()));
        services.AddScoped<RecipeService>(sp => new RecipeService(sp.GetRequiredService<ITenantStorageAccessor>()));
        services.AddScoped<InvoiceService>(sp => new InvoiceService(
            sp.GetRequiredService<ITenantStorageAccessor>(),
            sp.GetRequiredService<IngredientService>(),
            sp.GetRequiredService<RecipeService>()));
        services.AddScoped<StockCountService>(sp => new StockCountService(
            sp.GetRequiredService<ITenantStorageAccessor>(),
            sp.GetRequiredService<IngredientService>()));
        services.AddScoped<CashTerminal>(sp => new CashTerminal(sp.GetService<IHttpContextAccessor>()));
        services.AddScoped<SaleService>(sp => new SaleService(
            sp.GetRequiredService<ITenantStorageAccessor>(),
            sp.GetRequiredService<RecipeService>(),
            sp.GetRequiredService<IngredientService>(),
            sp.GetRequiredService<CashTerminal>()));
        services.AddScoped<CashRegisterService>(sp => new CashRegisterService(
            sp.GetRequiredService<ITenantStorageAccessor>(),
            sp.GetRequiredService<SaleService>(),
            sp.GetRequiredService<CashTerminal>()));
        services.AddScoped<SaleHistoryService>(sp => new SaleHistoryService(sp.GetRequiredService<ITenantStorageAccessor>()));
        services.AddScoped<UserService>(sp => new UserService(sp.GetRequiredService<ITenantStorageAccessor>()));
        services.AddScoped<BusinessSettingsService>(sp => new BusinessSettingsService(
            sp.GetRequiredService<ITenantStorageAccessor>(),
            sp.GetRequiredService<RecipeService>()));
        services.AddScoped<DataResetService>(sp => new DataResetService(
            sp.GetRequiredService<ITenantStorageAccessor>(),
            sp.GetRequiredService<AuthService>(),
            sp.GetService<DemoModeService>()));
        services.AddScoped<CatalogImportService>(sp => new CatalogImportService(
            sp.GetRequiredService<ITenantStorageAccessor>(),
            sp.GetRequiredService<IngredientService>(),
            sp.GetRequiredService<SupplierService>(),
            sp.GetRequiredService<ProductCategoryService>(),
            sp.GetRequiredService<ProductService>()));
        services.AddScoped<PurchasingIntelligenceService>(sp => new PurchasingIntelligenceService(
            sp.GetRequiredService<ITenantStorageAccessor>(),
            sp.GetRequiredService<IngredientService>(),
            sp.GetRequiredService<RecipeService>()));
        services.AddScoped<SupervisorAuthorizationService>(sp => new SupervisorAuthorizationService(
            sp.GetRequiredService<ITenantStorageAccessor>(),
            sp.GetRequiredService<AuthService>(),
            sp.GetService<TenantUserService>()));
        services.AddScoped<FiscalDocumentService>(sp => new FiscalDocumentService(
            sp.GetRequiredService<ITenantStorageAccessor>(),
            sp.GetService<IArcaClient>(),
            sp.GetRequiredService<AuthService>(),
            sp.GetService<DemoModeService>()));

        return services;
    }
}
