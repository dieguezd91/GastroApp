using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Tests;

public class MultiTenantSalesAndCashIsolationTests
{
    private sealed class SqliteDbContextFactory : IDbContextFactory<GastroDbContext>
    {
        private readonly DbContextOptions<GastroDbContext> _options;

        public SqliteDbContextFactory(DbContextOptions<GastroDbContext> options)
        {
            _options = options;
        }

        public GastroDbContext CreateDbContext() => new(_options);
    }

    private sealed class FullTenantCircuit
    {
        public AuthService Auth { get; }
        public ITenantStorageAccessor Accessor { get; }
        public ProductService Products { get; }
        public IngredientService Ingredients { get; }
        public RecipeService Recipes { get; }
        public SaleService Sales { get; }
        public SaleHistoryService SaleHistory { get; }
        public CashRegisterService Cash { get; }
        public BusinessSettingsService Fiscal { get; }
        public UserService Users { get; }
        public DataResetService Reset { get; }

        public FullTenantCircuit(
            DataStorageService legacyStorage,
            IAuthSessionStore sessionStore,
            TenantWorkspaceRegistry registry)
        {
            Auth = new AuthService(legacyStorage, sessionStore);
            Accessor = new TenantStorageAccessor(Auth, legacyStorage, registry);
            Products = new ProductService(Accessor);
            Ingredients = new IngredientService(Accessor);
            Recipes = new RecipeService(Accessor);
            Sales = new SaleService(Accessor, Recipes, Ingredients);
            SaleHistory = new SaleHistoryService(Accessor);
            Cash = new CashRegisterService(Accessor, Sales);
            Fiscal = new BusinessSettingsService(Accessor, Recipes);
            Users = new UserService(Accessor);
            Reset = new DataResetService(Accessor);
        }
    }

    private static async Task<(SqliteConnection Connection, IDbContextFactory<GastroDbContext> Factory)> CreateMigratedFactoryAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<GastroDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        IDbContextFactory<GastroDbContext> factory = new SqliteDbContextFactory(options);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        return (connection, factory);
    }

    [Fact]
    public async Task TwoConcurrentBusinesses_SalesCashFiscalAndReset_AreStrictlyIsolated()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var tenantUsers = new TenantUserService(factory);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        var bizA = await tenants.CreateBusinessAsync("rotiseria-a", "Rotisería A", TaxCondition.Monotributista, planTier: PlanTier.Local, subscriptionStatus: SubscriptionStatus.Active);
        var bizB = await tenants.CreateBusinessAsync("cafe-b", "Café B", TaxCondition.ResponsableInscripto, planTier: PlanTier.Local, subscriptionStatus: SubscriptionStatus.Active);

        var branchA = bizA.Branches.Single();
        var branchB = bizB.Branches.Single();

        await tenantUsers.CreateUserAsync(bizA.Id, "dueno", "Secreta123!", UserRole.Owner, "Dueño A", branchA.Id);
        await tenantUsers.CreateUserAsync(bizB.Id, "dueno", "Secreta123!", UserRole.Owner, "Dueño B", branchB.Id);

        var circuitA = new FullTenantCircuit(legacyStorage, sessionStore, registry);
        var circuitB = new FullTenantCircuit(legacyStorage, sessionStore, registry);

        Assert.True(circuitA.Auth.Login("rotiseria-a", "dueno", "Secreta123!"));
        Assert.True(circuitB.Auth.Login("cafe-b", "dueno", "Secreta123!"));

        var ownerA = circuitA.Auth.CurrentUser!;
        var ownerB = circuitB.Auth.CurrentUser!;

        // Fiscal settings are isolated per tenant.
        Assert.Equal(TaxCondition.Monotributista, circuitA.Fiscal.TaxCondition);
        Assert.Equal(TaxCondition.ResponsableInscripto, circuitB.Fiscal.TaxCondition);
        circuitA.Fiscal.SetTaxCondition(TaxCondition.Exento, ownerA);
        Assert.Equal(TaxCondition.Exento, circuitA.Fiscal.TaxCondition);
        Assert.Equal(TaxCondition.ResponsableInscripto, circuitB.Fiscal.TaxCondition);

        // Both businesses open cash registers concurrently with zero ID collision.
        circuitA.Cash.Open(10000m);
        circuitB.Cash.Open(25000m);
        var regA = circuitA.Cash.GetCurrent()!;
        var regB = circuitB.Cash.GetCurrent()!;
        Assert.NotEqual(regA.Id, regB.Id);

        var prodA = new Product { Name = "Pollo al spiedo", Price = 18000m, Cost = 9000m };
        circuitA.Products.Add(prodA);

        var prodB = new Product { Name = "Capuccino", Price = 4200m, Cost = 1100m };
        circuitB.Products.Add(prodB);

        // Both businesses complete sales concurrently.
        var saleA = new Sale
        {
            ClientOperationId = Guid.NewGuid(),
            Items = new List<SaleItem>
            {
                new() { ProductId = prodA.Id, ProductName = prodA.Name, Quantity = 1, Price = prodA.Price }
            },
            Payments = new List<SalePayment>
            {
                new() { PaymentMethod = PaymentMethod.Cash, Amount = 18000m, ReceivedAmount = 20000m }
            }
        };
        circuitA.Sales.Add(saleA, ownerA);

        var saleB = new Sale
        {
            ClientOperationId = Guid.NewGuid(),
            Items = new List<SaleItem>
            {
                new() { ProductId = prodB.Id, ProductName = prodB.Name, Quantity = 2, Price = prodB.Price }
            },
            Payments = new List<SalePayment>
            {
                new() { PaymentMethod = PaymentMethod.DebitCard, Amount = 8400m }
            }
        };
        circuitB.Sales.Add(saleB, ownerB);

        Assert.NotEqual(saleA.Id, saleB.Id);
        Assert.Equal(28000m, circuitA.Cash.GetExpectedCash(regA.Id));
        Assert.Equal(25000m, circuitB.Cash.GetExpectedCash(regB.Id));

        var historyA = circuitA.SaleHistory.GetHistory(new SaleHistoryFilter(), ownerA);
        var historyB = circuitB.SaleHistory.GetHistory(new SaleHistoryFilter(), ownerB);
        Assert.Single(historyA.Entries);
        Assert.Equal(saleA.Id, historyA.Entries[0].Id);
        Assert.Single(historyB.Entries);
        Assert.Equal(saleB.Id, historyB.Entries[0].Id);

        // Resetting Business A wipes ONLY Business A; Business B remains untouched in memory and DB.
        circuitA.Reset.ResetAll(ownerA);
        Assert.Empty(circuitA.Products.GetAll());
        Assert.Empty(circuitA.Sales.GetAll());
        Assert.False(circuitA.Cash.IsOpen());

        Assert.Single(circuitB.Products.GetAll(), p => p.Name == "Capuccino");
        Assert.Single(circuitB.Sales.GetAll(), s => s.Id == saleB.Id);
        Assert.True(circuitB.Cash.IsOpen());
        Assert.Equal(TaxCondition.ResponsableInscripto, circuitB.Fiscal.TaxCondition);

        // Cold restart reload confirms DB persistence kept Business B intact while Business A was reset.
        var freshRegistry = new TenantWorkspaceRegistry(bridge);
        var freshA = new FullTenantCircuit(legacyStorage, sessionStore, freshRegistry);
        var freshB = new FullTenantCircuit(legacyStorage, sessionStore, freshRegistry);
        Assert.True(freshA.Auth.Login("rotiseria-a", "dueno", "Secreta123!"));
        Assert.True(freshB.Auth.Login("cafe-b", "dueno", "Secreta123!"));

        Assert.Empty(freshA.Products.GetAll());
        Assert.Empty(freshA.Sales.GetAll());
        Assert.Single(freshB.Products.GetAll(), p => p.Name == "Capuccino");
        Assert.Single(freshB.Sales.GetAll(), s => s.Id == saleB.Id);
        Assert.True(freshB.Cash.IsOpen());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProgramDiGraph_ValidatesScopesAndResolvesAllServicesWithoutCycles(bool postgresConfigured)
    {
        var configValues = postgresConfigured
            ? new Dictionary<string, string?> { ["ConnectionStrings:Default"] = "Host=localhost;Database=gastroapp;Username=postgres;Password=test" }
            : new Dictionary<string, string?>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(configValues).Build();

        var services = new ServiceCollection();
        services.AddHttpContextAccessor();
        services.AddGastroDomainServices();
        services.AddGastroPersistence(config);
        if (!postgresConfigured)
        {
            services.AddSingleton<DataStorageService>(_ => DataStorageService.CreatePostgresBacked());
        }

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AuthService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<PlanAccessService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ProductService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<InvoiceService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SaleService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<CashRegisterService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SaleHistoryService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<BusinessSettingsService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<UserService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<DataResetService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAuthSessionStore>());
    }
}
