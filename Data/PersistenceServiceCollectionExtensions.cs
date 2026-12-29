using GastroApp.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GastroApp.Data;

/// <summary>Registers EF Core DbContextFactory, tenant services, billing, and persistent auth session stores for Blazor Server.</summary>
public static class PersistenceServiceCollectionExtensions
{
    public static IServiceCollection AddGastroPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var isPostgresConfigured = PostgresConnectionResolver.IsConfigured(configuration);

        services.AddDbContextFactory<GastroDbContext>(options =>
        {
            var connectionString = PostgresConnectionResolver.ResolveConnectionString(configuration);
            if (connectionString is null)
            {
                options.UseNpgsql();
            }
            else
            {
                options.UseNpgsql(connectionString, npgsql => npgsql.ExecutionStrategy(d => new OutageExecutionStrategy(d)));
            }
        });

        services.Configure<MercadoPagoBillingOptions>(
            configuration.GetSection(MercadoPagoBillingOptions.SectionName));
        services.Configure<DemoOptions>(
            configuration.GetSection(DemoOptions.SectionName));
        services.AddSingleton<DemoModeService>();

        services.AddHttpClient<IMercadoPagoClient, MercadoPagoHttpClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.Configure<ArcaOptions>(
            configuration.GetSection(ArcaOptions.SectionName));
        // If ARCA answers after we gave up, it refuses another ticket for hours: the wait is long.
        services.AddHttpClient(nameof(ArcaAccess), client => client.Timeout = TimeSpan.FromSeconds(60));
        services.AddSingleton<IArcaAccess>(sp => new ArcaAccess(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IOptions<ArcaOptions>>(),
            sp.GetRequiredService<ILogger<ArcaAccess>>(),
            isPostgresConfigured ? sp.GetRequiredService<IDbContextFactory<GastroDbContext>>() : null));
        services.AddHttpClient<IArcaClient, ArcaHttpClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddSingleton<BillingSubscriptionService>(sp => new BillingSubscriptionService(
            sp.GetRequiredService<IDbContextFactory<GastroDbContext>>(),
            sp.GetRequiredService<IOptions<MercadoPagoBillingOptions>>(),
            sp.GetRequiredService<IMercadoPagoClient>(),
            sp.GetRequiredService<ILogger<BillingSubscriptionService>>(),
            isPostgresConfigured,
            demoMode: sp.GetService<DemoModeService>()));

        services.AddSingleton<TenantService>();
        services.AddSingleton<TenantUserService>(sp => new TenantUserService(
            sp.GetRequiredService<IDbContextFactory<GastroDbContext>>(),
            sp.GetService<TenantWorkspaceRegistry>()));
        services.AddSingleton<TenantRegistrationService>(sp => new TenantRegistrationService(
            sp.GetRequiredService<IDbContextFactory<GastroDbContext>>(),
            sp.GetService<TenantWorkspaceRegistry>(),
            sp.GetService<DemoModeService>()));
        services.AddSingleton<PostgresCatalogAndPurchasingStore>();
        services.AddSingleton<PostgresSalesAndCashStore>();
        services.AddSingleton<PostgresWorkspaceBridge>();
        services.AddSingleton<DemoTenantService>(sp => new DemoTenantService(
            sp.GetRequiredService<IDbContextFactory<GastroDbContext>>(),
            sp.GetRequiredService<DemoModeService>(),
            sp.GetRequiredService<PostgresWorkspaceBridge>(),
            sp.GetService<TenantWorkspaceRegistry>(),
            sp.GetRequiredService<ILogger<DemoTenantService>>(),
            isPostgresConfigured));
        services.AddHostedService(sp => new DemoResetHostedService(
            sp.GetRequiredService<DemoModeService>(),
            sp.GetRequiredService<DemoTenantService>(),
            sp.GetRequiredService<ILogger<DemoResetHostedService>>(),
            isPostgresConfigured));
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
            services.AddSingleton<PostgresOrderStore>();
            services.AddSingleton<PostgresCustomerStore>();
            services.AddScoped<AccountService>();
            services.AddScoped<OrderService>();
            services.AddScoped<TakeawayService>();
            services.AddScoped<CustomerService>();
            services.AddScoped<ProductionService>();
            services.AddScoped<ExpenseService>();
            services.AddScoped<ManagementReportService>();
            services.AddScoped<ManagementNoticeService>();
            services.AddScoped<PublicMenuService>();
            services.AddScoped<BackupService>();
        }

        return services;
    }
}
