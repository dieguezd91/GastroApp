using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class PostgresCatalogAndPurchasingTests
{
    private sealed class SqliteDbContextFactory : IDbContextFactory<GastroDbContext>
    {
        private readonly DbContextOptions<GastroDbContext> _options;

        public SqliteDbContextFactory(SqliteConnection connection)
        {
            _options = new DbContextOptionsBuilder<GastroDbContext>()
                .UseSqlite(connection)
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                .Options;
        }

        public GastroDbContext CreateDbContext() => new(_options);

        public Task<GastroDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }

    private static async Task<(SqliteConnection Connection, IDbContextFactory<GastroDbContext> Factory)> CreateMigratedFactoryAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new SqliteDbContextFactory(connection);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        return (connection, factory);
    }

    [Fact]
    public async Task CatalogAndPurchasingMigration_EnforcesTenantIsolation_UniqueConstraints_AndRecipeRestrict()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;
        await using var db = await factory.CreateDbContextAsync();

        var b1 = new Business { Slug = "uno", Name = "Uno" };
        var b2 = new Business { Slug = "dos", Name = "Dos" };
        db.Businesses.AddRange(b1, b2);
        await db.SaveChangesAsync();

        // Same category name allowed across two businesses; case-insensitive duplicate within one business rejected.
        db.ProductCategories.AddRange(
            new ProductCategory { BusinessId = b1.Id, Name = "Cafetería" },
            new ProductCategory { BusinessId = b2.Id, Name = "Cafetería" });
        await db.SaveChangesAsync();

        db.ProductCategories.Add(new ProductCategory { BusinessId = b1.Id, Name = "CAFETERÍA" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // Same supplier CUIT allowed across two businesses; duplicate CUIT within same business rejected;
        // multiple empty-CUIT legacy suppliers in same business are allowed by filtered unique index.
        db.Suppliers.AddRange(
            new Supplier { BusinessId = b1.Id, Name = "Molino A", Cuit = "30712345671", TaxCondition = TaxCondition.ResponsableInscripto },
            new Supplier { BusinessId = b2.Id, Name = "Molino B", Cuit = "30712345671", TaxCondition = TaxCondition.ResponsableInscripto },
            new Supplier { BusinessId = b1.Id, Name = "Legado 1", Cuit = "" },
            new Supplier { BusinessId = b1.Id, Name = "Legado 2", Cuit = "" });
        await db.SaveChangesAsync();

        db.Suppliers.Add(new Supplier { BusinessId = b1.Id, Name = "Molino Dup", Cuit = "30712345671", TaxCondition = TaxCondition.ResponsableInscripto });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // DeleteBehavior.Restrict blocks deleting a Recipe referenced by Product.RecipeId.
        var recipe = new Recipe { BusinessId = b1.Id, Name = "Base", Yield = 1 };
        db.Recipes.Add(recipe);
        await db.SaveChangesAsync();

        db.Products.Add(new Product { BusinessId = b1.Id, Name = "Producto", Price = 100m, RecipeId = recipe.Id });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var recipeToDelete = await db.Recipes.SingleAsync(r => r.Id == recipe.Id);
        db.Recipes.Remove(recipeToDelete);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task PostgresCatalogAndPurchasingStore_HandlesInvoiceLifecycle_P10AndP11Atomically()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var users = new TenantUserService(factory);
        var store = new PostgresCatalogAndPurchasingStore(factory);

        var biz = await tenants.CreateBusinessAsync("panaderia-sur", "Panadería Sur", TaxCondition.ResponsableInscripto);
        var branch = (await tenants.GetBranchesAsync(biz.Id)).Single();
        var owner = await users.EnsureDefaultOwnerAsync(biz.Id);

        var category = await store.CreateCategoryAsync(biz.Id, "Panificados");
        var flour = await store.CreateIngredientAsync(biz.Id, branch.Id, "Harina 000", "kg", minStock: 5m);
        var supplier = await store.CreateSupplierAsync(biz.Id, "Molino Sur", "30-71234567-1", TaxCondition.ResponsableInscripto);

        var recipe = await store.CreateRecipeAsync(
            biz.Id,
            "Masa Medialunas",
            yield: 4,
            [new RecipeIngredient { IngredientId = flour.Id, IngredientName = flour.Name, Quantity = 1m, Unit = "kg" }]);

        var product = await store.CreateProductAsync(
            biz.Id, "Medialunas", price: 120m, cost: null, categoryId: category.Id, recipeId: recipe.Id);
        Assert.Equal(recipe.Id, product.RecipeId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteRecipeAsync(biz.Id, recipe.Id));

        var inv1 = await store.RegisterInvoiceAsync(biz.Id, branch.Id, new Invoice
        {
            SupplierId = supplier.Id,
            InvoiceNumber = "A-0001-00000001",
            Type = InvoiceType.A,
            Items = [new InvoiceItem { IngredientId = flour.Id, IngredientName = flour.Name, Quantity = 10m, Unit = "kg", UnitPrice = 100m, VatRate = 21m }],
            OtherTaxes = [new InvoiceTax { Kind = InvoiceTaxKind.PercepcionIibb, Detail = "CABA", Amount = 50m }]
        }, owner);

        // Responsable Inscripto: recipe cost uses net price (100 * 1 / 4 = 25).
        await using (var db = await factory.CreateDbContextAsync())
        {
            var storedFlour = await db.Ingredients.SingleAsync(i => i.Id == flour.Id);
            var storedRecipe = await db.Recipes.SingleAsync(r => r.Id == recipe.Id);
            Assert.Equal(10m, storedFlour.CurrentStock);
            Assert.Equal(100m, storedRecipe.TotalCost);
            Assert.Equal(25m, storedRecipe.UnitCost);
        }

        var inv2 = await store.RegisterInvoiceAsync(biz.Id, branch.Id, new Invoice
        {
            Date = DateTime.UtcNow.AddMinutes(1),
            SupplierId = supplier.Id,
            InvoiceNumber = "A-0001-00000002",
            Type = InvoiceType.A,
            Items = [new InvoiceItem { IngredientId = flour.Id, IngredientName = flour.Name, Quantity = 20m, Unit = "kg", UnitPrice = 200m, VatRate = 21m }]
        }, owner);

        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Equal(30m, (await db.Ingredients.SingleAsync(i => i.Id == flour.Id)).CurrentStock);
            Assert.Equal(50m, (await db.Recipes.SingleAsync(r => r.Id == recipe.Id)).UnitCost);
        }

        // Cancel inv2 -> stock returns to 10 kg, recipe cost reverts to 25.
        await store.CancelInvoiceAsync(biz.Id, branch.Id, inv2.Id, "Error de carga", owner);
        await using (var db = await factory.CreateDbContextAsync())
        {
            var cancelled = await db.Invoices.SingleAsync(i => i.Id == inv2.Id);
            Assert.Equal(InvoiceStatus.Cancelled, cancelled.Status);
            Assert.Equal("Error de carga", cancelled.CancellationReason);
            Assert.Equal(10m, (await db.Ingredients.SingleAsync(i => i.Id == flour.Id)).CurrentStock);
            Assert.Equal(25m, (await db.Recipes.SingleAsync(r => r.Id == recipe.Id)).UnitCost);
        }

        // Invalid correction rolls back atomically.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CorrectInvoiceAsync(biz.Id, branch.Id, inv1.Id, new Invoice
            {
                SupplierId = supplier.Id,
                Type = InvoiceType.C,
                Items = [new InvoiceItem { IngredientId = flour.Id, Quantity = 12m, Unit = "kg", UnitPrice = 120m }]
            }, "Fallo", owner));

        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Equal(InvoiceStatus.Active, (await db.Invoices.SingleAsync(i => i.Id == inv1.Id)).Status);
            Assert.Equal(10m, (await db.Ingredients.SingleAsync(i => i.Id == flour.Id)).CurrentStock);
        }

        // Valid correction replaces inv1 with 12 kg at $120 -> stock 12 kg, recipe cost 30.
        var replaced = await store.CorrectInvoiceAsync(biz.Id, branch.Id, inv1.Id, new Invoice
        {
            Date = DateTime.UtcNow.AddMinutes(2),
            SupplierId = supplier.Id,
            InvoiceNumber = "A-0001-00000003",
            Type = InvoiceType.A,
            Items = [new InvoiceItem { IngredientId = flour.Id, IngredientName = flour.Name, Quantity = 12m, Unit = "kg", UnitPrice = 120m, VatRate = 21m }]
        }, "Kilos y precio corregidos", owner);

        Assert.Equal(inv1.Id, replaced.ReplacesInvoiceId);
        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Equal(InvoiceStatus.Cancelled, (await db.Invoices.SingleAsync(i => i.Id == inv1.Id)).Status);
            Assert.Equal(12m, (await db.Ingredients.SingleAsync(i => i.Id == flour.Id)).CurrentStock);
            Assert.Equal(30m, (await db.Recipes.SingleAsync(r => r.Id == recipe.Id)).UnitCost);
            Assert.Contains(await db.StockMovements.ToListAsync(), m => m.Type == StockMovementType.InvoiceReversal && m.InvoiceId == inv1.Id && m.Quantity == -10m);
            Assert.Contains(await db.StockMovements.ToListAsync(), m => m.Type == StockMovementType.InvoiceReceipt && m.InvoiceId == replaced.Id && m.Quantity == 12m);
        }
    }
}
