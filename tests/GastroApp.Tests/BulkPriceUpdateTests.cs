using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class BulkPriceUpdateTests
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

    [Fact]
    public void BulkPriceUpdate_AppliesPercentages_CategoryScopes_ActiveFilter_RoundingSteps_AndAtomicity()
    {
        var storage = DataStorageService.CreatePostgresBacked();
        var admin = new User { Id = 1, Username = "admin", PasswordHash = "hash-admin", Role = UserRole.Owner, IsActive = true };
        var cashier = new User { Id = 2, Username = "caja", PasswordHash = "hash-caja", Role = UserRole.Cashier, IsActive = true };
        storage.Users.AddRange([admin, cashier]);

        var categories = new ProductCategoryService(storage);
        var beverages = new ProductCategory { Name = "Bebidas" };
        var bakery = new ProductCategory { Name = "Panadería" };
        categories.Add(beverages);
        categories.Add(bakery);

        var products = new ProductService(storage);
        var cafe = new Product { Name = "Café", Price = 1230m, Cost = 400m, CategoryId = beverages.Id, IsActive = true };
        var te = new Product { Name = "Té", Price = 1000m, Cost = 300m, CategoryId = beverages.Id, IsActive = false };
        var medialuna = new Product { Name = "Medialuna", Price = 840m, Cost = 350m, CategoryId = bakery.Id, IsActive = true };
        var agua = new Product { Name = "Agua", Price = 900m, Cost = null, CategoryId = null, IsActive = true };
        products.Add(cafe);
        products.Add(te);
        products.Add(medialuna);
        products.Add(agua);

        // 1. Specific category + OnlyActive = true + +10% + round to $100: Café 1230 * 1.10 = 1353 -> 1400; Té remains 1000.
        var res1 = products.ApplyBulkPriceUpdate(
            new BulkPriceUpdateRequest(10m, BulkPriceCategoryScope.SpecificCategory, beverages.Id, OnlyActive: true, RoundingStep: 100m),
            admin);
        Assert.Equal(1, res1.UpdatedCount);
        Assert.Equal(1400m, products.GetById(cafe.Id)!.Price);
        Assert.Equal(1000m, products.GetById(te.Id)!.Price);
        Assert.Equal(840m, products.GetById(medialuna.Id)!.Price);

        // 2. Uncategorized + -10% + round to $50: Agua 900 * 0.90 = 810 -> 800.
        var res2 = products.ApplyBulkPriceUpdate(
            new BulkPriceUpdateRequest(-10m, BulkPriceCategoryScope.Uncategorized, OnlyActive: true, RoundingStep: 50m),
            admin);
        Assert.Equal(1, res2.UpdatedCount);
        Assert.Equal(800m, products.GetById(agua.Id)!.Price);

        // 3. All + OnlyActive = false + +25% + exact (step 0): includes inactive Té (1000 -> 1250).
        var res3 = products.ApplyBulkPriceUpdate(
            new BulkPriceUpdateRequest(25m, BulkPriceCategoryScope.All, OnlyActive: false, RoundingStep: 0m),
            admin);
        Assert.Equal(4, res3.UpdatedCount);
        Assert.Equal(1250m, products.GetById(te.Id)!.Price);
        Assert.Equal(1050m, products.GetById(medialuna.Id)!.Price);

        // 4. Non-catalog role denied without mutating state.
        var beforeDenied = products.GetById(cafe.Id)!.Price;
        Assert.Throws<UnauthorizedAccessException>(() =>
            products.ApplyBulkPriceUpdate(new BulkPriceUpdateRequest(10m), cashier));
        Assert.Equal(beforeDenied, products.GetById(cafe.Id)!.Price);

        // 5. Invalid percentage / zero-price outcome leaves all prices untouched.
        Assert.Throws<InvalidOperationException>(() =>
            products.ApplyBulkPriceUpdate(new BulkPriceUpdateRequest(0m), admin));
        Assert.Throws<InvalidOperationException>(() =>
            products.ApplyBulkPriceUpdate(new BulkPriceUpdateRequest(-90m, RoundingStep: 1000m), admin));
        Assert.Equal(beforeDenied, products.GetById(cafe.Id)!.Price);
    }

    [Fact]
    public async Task BulkPriceUpdate_EnforcesActivePlanAccess()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var _ = connection;

        var options = new DbContextOptionsBuilder<GastroDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        IDbContextFactory<GastroDbContext> factory = new SqliteDbContextFactory(options);
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        var tenants = new TenantService(factory);
        var tenantUsers = new TenantUserService(factory);
        var registration = new TenantRegistrationService(factory);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        var reg = await registration.RegisterBusinessAsync("Café Vencido", "cafe-vencido-bulk", "dueno", "Secreta123");
        var auth = new AuthService(legacyStorage, sessionStore);
        Assert.True(auth.Login("cafe-vencido-bulk", "dueno", "Secreta123"));

        var accessor = new TenantStorageAccessor(auth, legacyStorage, registry, new PlanAccessService(auth));
        var products = new ProductService(accessor);
        products.Add(new Product { Name = "Espresso", Price = 2000m });

        await tenants.UpdatePlanAsync(reg.Business.Id, PlanTier.Recetas, SubscriptionStatus.Trial, DateTime.UtcNow.AddMinutes(-1));
        auth.RefreshContext();

        Assert.Throws<PlanAccessDeniedException>(() => products.PreviewBulkPriceUpdate(new BulkPriceUpdateRequest(10m)));
        Assert.Throws<PlanAccessDeniedException>(() => products.ApplyBulkPriceUpdate(new BulkPriceUpdateRequest(10m), auth.CurrentUser));
        Assert.Equal(2000m, products.GetAll().Single().Price);
    }
}
