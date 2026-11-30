using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class MultiTenantCatalogIsolationTests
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

    private sealed class TenantCircuit
    {
        public AuthService Auth { get; }
        public ITenantStorageAccessor Accessor { get; }
        public ProductCategoryService Categories { get; }
        public ProductService Products { get; }
        public SupplierService Suppliers { get; }
        public IngredientService Ingredients { get; }
        public RecipeService Recipes { get; }
        public InvoiceService Invoices { get; }
        public StockCountService StockCounts { get; }

        public TenantCircuit(
            DataStorageService legacyStorage,
            IAuthSessionStore sessionStore,
            TenantWorkspaceRegistry registry)
        {
            Auth = new AuthService(legacyStorage, sessionStore);
            Accessor = new TenantStorageAccessor(Auth, legacyStorage, registry);
            Categories = new ProductCategoryService(Accessor);
            Products = new ProductService(Accessor);
            Suppliers = new SupplierService(Accessor);
            Ingredients = new IngredientService(Accessor);
            Recipes = new RecipeService(Accessor);
            Invoices = new InvoiceService(Accessor, Ingredients, Recipes);
            StockCounts = new StockCountService(Accessor, Ingredients);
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
    public async Task TwoConcurrentBusinesses_CatalogRecipesStockAndPurchasing_AreCompletelyIsolatedWithZeroIdCollisions()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var tenantUsers = new TenantUserService(factory);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        var bizA = await tenants.CreateBusinessAsync("cafe-norte", "Café Norte", TaxCondition.Monotributista);
        var bizB = await tenants.CreateBusinessAsync("panaderia-sur", "Panadería Sur", TaxCondition.ResponsableInscripto);

        var branchA = bizA.Branches.Single();
        var branchB = bizB.Branches.Single();

        await tenantUsers.CreateUserAsync(bizA.Id, "owner", "Secreta123!", UserRole.Owner, "Norte", branchA.Id);
        await tenantUsers.CreateUserAsync(bizB.Id, "owner", "Secreta123!", UserRole.Owner, "Sur", branchB.Id);

        var circuitA = new TenantCircuit(legacyStorage, sessionStore, registry);
        var circuitB = new TenantCircuit(legacyStorage, sessionStore, registry);

        // Unauthenticated circuit fails closed (empty reads, throws on mutation).
        Assert.Empty(circuitA.Products.GetAll());
        Assert.Empty(circuitA.Recipes.GetAll());
        Assert.Throws<UnauthorizedAccessException>(() =>
            circuitA.Categories.Add(new ProductCategory { Name = "Bloqueada" }));

        Assert.True(circuitA.Auth.Login("cafe-norte", "owner", "Secreta123!"));
        Assert.True(circuitB.Auth.Login("panaderia-sur", "owner", "Secreta123!"));

        var ownerA = circuitA.Auth.CurrentUser!;
        var ownerB = circuitB.Auth.CurrentUser!;

        // New businesses start clean without demo seed items.
        Assert.Empty(circuitA.Products.GetAll());
        Assert.Empty(circuitB.Products.GetAll());

        // Interleaved writes across both tenants (must never collide on DB primary keys).
        var catA = new ProductCategory { Name = "Cafetería" };
        circuitA.Categories.Add(catA);

        var catB = new ProductCategory { Name = "Panificados" };
        circuitB.Categories.Add(catB);

        Assert.NotEqual(catA.Id, catB.Id);

        var supA = new Supplier { Name = "Tostadores Norte", Cuit = "30712345671", TaxCondition = TaxCondition.Monotributista };
        circuitA.Suppliers.Add(supA);

        var supB = new Supplier { Name = "Molinos Sur", Cuit = "30712345671", TaxCondition = TaxCondition.ResponsableInscripto };
        circuitB.Suppliers.Add(supB);

        Assert.NotEqual(supA.Id, supB.Id);

        var ingA = new Ingredient { Name = "Café en grano", Unit = "kg", IsActive = true };
        circuitA.Ingredients.Add(ingA, ownerA);

        var ingB = new Ingredient { Name = "Harina 0000", Unit = "kg", IsActive = true };
        circuitB.Ingredients.Add(ingB, ownerB);

        Assert.NotEqual(ingA.Id, ingB.Id);

        var invA = new Invoice
        {
            Date = DateTime.Today,
            SupplierId = supA.Id,
            InvoiceNumber = "C-0001-00000010",
            Type = InvoiceType.C,
            Items = new List<InvoiceItem>
            {
                new() { IngredientId = ingA.Id, IngredientName = ingA.Name, Quantity = 5m, Unit = "kg", UnitPrice = 18000m }
            }
        };
        circuitA.Invoices.Add(invA, ownerA);

        var invB = new Invoice
        {
            Date = DateTime.Today,
            SupplierId = supB.Id,
            InvoiceNumber = "A-0002-00000020",
            Type = InvoiceType.A,
            Items = new List<InvoiceItem>
            {
                new() { IngredientId = ingB.Id, IngredientName = ingB.Name, Quantity = 25m, Unit = "kg", UnitPrice = 1200m, VatRate = 10.5m }
            }
        };
        circuitB.Invoices.Add(invB, ownerB);

        Assert.NotEqual(invA.Id, invB.Id);
        Assert.Equal(5m, circuitA.Ingredients.GetById(ingA.Id)!.CurrentStock);
        Assert.Equal(25m, circuitB.Ingredients.GetById(ingB.Id)!.CurrentStock);

        var recA = new Recipe
        {
            Name = "Flat White",
            Yield = 1,
            Ingredients = new List<RecipeIngredient>
            {
                new() { IngredientId = ingA.Id, IngredientName = ingA.Name, Quantity = 20m, Unit = "gr" }
            }
        };
        circuitA.Recipes.Add(recA);

        var recB = new Recipe
        {
            Name = "Pan de Campo",
            Yield = 2,
            Ingredients = new List<RecipeIngredient>
            {
                new() { IngredientId = ingB.Id, IngredientName = ingB.Name, Quantity = 1m, Unit = "kg" }
            }
        };
        circuitB.Recipes.Add(recB);

        Assert.True(recA.UnitCost > 0m);
        Assert.True(recB.UnitCost > 0m);
        Assert.NotEqual(recA.Id, recB.Id);

        var prodA = new Product { Name = "Flat White", Price = 4500m, Cost = recA.UnitCost, CategoryId = catA.Id, RecipeId = recA.Id };
        circuitA.Products.Add(prodA);

        var prodB = new Product { Name = "Pan de Campo", Price = 3800m, Cost = recB.UnitCost, CategoryId = catB.Id, RecipeId = recB.Id };
        circuitB.Products.Add(prodB);

        // Physical stock count in tenant A only affects tenant A.
        var previewA = circuitA.StockCounts.Preview(new[]
        {
            new StockCountLineInput { IngredientId = ingA.Id, CountedStock = 4.5m }
        });
        circuitA.StockCounts.Confirm(new StockCountRequest
        {
            Confirmed = true,
            Notes = "Control semanal",
            Lines = new List<StockCountLineInput>
            {
                new()
                {
                    IngredientId = ingA.Id,
                    ExpectedStock = previewA.Lines.Single().ExpectedStock,
                    CountedStock = 4.5m,
                    Reason = "Merma molino"
                }
            }
        }, ownerA);

        // Strict cross-tenant isolation assertions.
        Assert.Single(circuitA.Products.GetAll(), p => p.Name == "Flat White");
        Assert.DoesNotContain(circuitA.Products.GetAll(), p => p.Name == "Pan de Campo");
        Assert.Single(circuitA.Recipes.GetAll(), r => r.Name == "Flat White");
        Assert.Single(circuitA.StockCounts.GetHistory());
        Assert.Equal(4.5m, circuitA.Ingredients.GetById(ingA.Id)!.CurrentStock);

        Assert.Single(circuitB.Products.GetAll(), p => p.Name == "Pan de Campo");
        Assert.DoesNotContain(circuitB.Products.GetAll(), p => p.Name == "Flat White");
        Assert.Single(circuitB.Recipes.GetAll(), r => r.Name == "Pan de Campo");
        Assert.Empty(circuitB.StockCounts.GetHistory());
        Assert.Equal(25m, circuitB.Ingredients.GetById(ingB.Id)!.CurrentStock);

        // Same-circuit tenant switch immediately swaps isolated workspace.
        circuitA.Auth.Logout();
        Assert.Empty(circuitA.Products.GetAll());
        Assert.True(circuitA.Auth.Login("panaderia-sur", "owner", "Secreta123!"));
        Assert.Single(circuitA.Products.GetAll(), p => p.Name == "Pan de Campo");

        // Fresh registry (cold restart simulation) rehydrates both tenants cleanly from DB.
        var freshRegistry = new TenantWorkspaceRegistry(bridge);
        var freshA = new TenantCircuit(legacyStorage, sessionStore, freshRegistry);
        var freshB = new TenantCircuit(legacyStorage, sessionStore, freshRegistry);
        Assert.True(freshA.Auth.Login("cafe-norte", "owner", "Secreta123!"));
        Assert.True(freshB.Auth.Login("panaderia-sur", "owner", "Secreta123!"));

        Assert.Single(freshA.Products.GetAll(), p => p.Name == "Flat White");
        Assert.Equal(4.5m, freshA.Ingredients.GetById(ingA.Id)!.CurrentStock);
        Assert.Single(freshB.Products.GetAll(), p => p.Name == "Pan de Campo");
        Assert.Equal(25m, freshB.Ingredients.GetById(ingB.Id)!.CurrentStock);
    }
}
