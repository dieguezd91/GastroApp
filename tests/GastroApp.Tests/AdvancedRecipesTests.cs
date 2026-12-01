using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class AdvancedRecipesTests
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

    private static (DataStorageService Storage, IngredientService Ingredients, InvoiceService Invoices, RecipeService Recipes, ProductService Products, SaleService Sales, User Owner) CreateStack()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"gastro-m14-{Guid.NewGuid():N}.json");
        var storage = new DataStorageService(tempFile);
        storage.Users.Clear();
        storage.Products.Clear();
        storage.ProductCategories.Clear();
        storage.Ingredients.Clear();
        storage.Recipes.Clear();
        storage.Suppliers.Clear();
        storage.Invoices.Clear();
        storage.Sales.Clear();
        storage.SaleRefunds.Clear();
        storage.CashRegisters.Clear();
        storage.CashMovements.Clear();
        storage.CashCounts.Clear();
        storage.Summaries.Clear();
        storage.StockMovements.Clear();
        storage.StockCounts.Clear();

        var users = new UserService(storage);
        users.Add(new User { Username = "owner", PasswordHash = "Clave123!", Role = UserRole.Owner });
        var owner = storage.Users.Single();

        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        var recipes = new RecipeService(storage, invoices);
        invoices.SetRecipeService(recipes);
        new BusinessSettingsService(storage, recipes).SetTaxCondition(TaxCondition.ResponsableInscripto, owner);
        var products = new ProductService(storage);
        var sales = new SaleService(storage);
        sales.SetRecipeService(recipes);
        sales.SetIngredientService(ingredients);
        new CashRegisterService(storage, sales).Open(100m);

        return (storage, ingredients, invoices, recipes, products, sales, owner);
    }

    private static Supplier AddSupplier(DataStorageService storage)
    {
        var supplier = new Supplier
        {
            Id = storage.GetNextSupplierId(),
            Name = "Proveedor A",
            Cuit = "30712345671",
            TaxCondition = TaxCondition.ResponsableInscripto
        };
        storage.Suppliers.Add(supplier);
        return supplier;
    }

    private static void RegisterPurchase(InvoiceService invoices, Supplier supplier, User owner, Ingredient ingredient, decimal qty, decimal netPrice)
    {
        invoices.Add(new Invoice
        {
            Date = DateTime.UtcNow,
            SupplierId = supplier.Id,
            Type = InvoiceType.A,
            Items =
            [
                new InvoiceItem
                {
                    IngredientId = ingredient.Id,
                    IngredientName = ingredient.Name,
                    Quantity = qty,
                    Unit = ingredient.Unit,
                    UnitPrice = netPrice,
                    VatRate = 21m
                }
            ]
        }, owner);
    }

    [Fact]
    public void WastePercent_AppliesToCosting_StockDeduction_AndPosAvailability()
    {
        var (storage, ingredients, invoices, recipes, products, sales, owner) = CreateStack();
        var supplier = AddSupplier(storage);

        var papa = new Ingredient { Name = "Papa", Unit = "kg", CurrentStock = 0m };
        ingredients.Add(papa, owner);
        RegisterPurchase(invoices, supplier, owner, papa, qty: 10m, netPrice: 1000m);

        // Net 0.8 kg with 20% peel waste => 0.8 / 0.8 = 1.0 kg gross => $1,000 total.
        // Yield 5 portions with 20% recipe waste => effective yield = 4 portions => $250/portion.
        var pure = new Recipe
        {
            Name = "Puré",
            Yield = 5,
            WastePercent = 20m,
            Ingredients =
            [
                new RecipeIngredient { IngredientId = papa.Id, IngredientName = papa.Name, Quantity = 0.8m, Unit = "kg", WastePercent = 20m }
            ]
        };
        recipes.Add(pure);

        Assert.Equal(1000m, pure.TotalCost);
        Assert.Equal(250m, pure.UnitCost);
        Assert.False(pure.HasUnknownCost);

        var product = new Product { Name = "Puré Guarnición", Price = 600m, RecipeId = pure.Id, IsActive = true };
        products.Add(product);

        // Per portion stock needed: 1.0 kg / 4 effective portions = 0.25 kg/portion.
        // With 10 kg stock => 40 portions available.
        Assert.Equal(40, sales.GetAvailability(Array.Empty<SaleItem>(), product).MaxAdditionalUnits);

        var sale = new Sale
        {
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 4 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 2400m, ReceivedAmount = 2400m }]
        };
        sales.Add(sale, owner);

        Assert.Equal(9.0m, papa.CurrentStock);
        Assert.Equal(1.0m, Assert.Single(sale.StockConsumption!).Quantity);

        Assert.Throws<InvalidOperationException>(() => RecipeCostMath.ValidateWastePercent(-1m, "Merma"));
        Assert.Throws<InvalidOperationException>(() => RecipeCostMath.ValidateWastePercent(100m, "Merma"));
    }

    [Fact]
    public void NestedSubRecipes_CalculateCosts_DeductAggregatedStock_AndRecalculateParentsOnInvoiceOrEdit()
    {
        var (storage, ingredients, invoices, recipes, products, sales, owner) = CreateStack();
        var supplier = AddSupplier(storage);

        var tomate = new Ingredient { Name = "Tomate", Unit = "kg", CurrentStock = 0m };
        var harina = new Ingredient { Name = "Harina", Unit = "kg", CurrentStock = 0m };
        ingredients.Add(tomate, owner);
        ingredients.Add(harina, owner);
        RegisterPurchase(invoices, supplier, owner, tomate, qty: 20m, netPrice: 200m);
        RegisterPurchase(invoices, supplier, owner, harina, qty: 20m, netPrice: 100m);

        // Level 1 (C): Salsa Base -> Yield 4, uses 1 kg Tomate ($200) + 0.2 kg Harina ($20) => Total 220, Unit 55
        var salsaBase = new Recipe
        {
            Name = "Salsa Base",
            Yield = 4,
            Ingredients =
            [
                new RecipeIngredient { IngredientId = tomate.Id, IngredientName = tomate.Name, Quantity = 1m, Unit = "kg" },
                new RecipeIngredient { IngredientId = harina.Id, IngredientName = harina.Name, Quantity = 0.2m, Unit = "kg" }
            ]
        };
        recipes.Add(salsaBase);
        Assert.Equal(55m, salsaBase.UnitCost);

        // Level 2 (B): Salsa Especial -> Yield 2, uses 2 portions of Salsa Base ($110) + 0.5 kg Tomate ($100) => Total 210, Unit 105
        var salsaEspecial = new Recipe
        {
            Name = "Salsa Especial",
            Yield = 2,
            Ingredients =
            [
                new RecipeIngredient { IngredientId = tomate.Id, IngredientName = tomate.Name, Quantity = 0.5m, Unit = "kg" }
            ],
            SubRecipes =
            [
                new RecipeSubRecipe { SubRecipeId = salsaBase.Id, Quantity = 2m }
            ]
        };
        recipes.Add(salsaEspecial);
        Assert.Equal(210m, salsaEspecial.TotalCost);
        Assert.Equal(105m, salsaEspecial.UnitCost);

        // Level 3 (A): Pizza -> Yield 1, uses 1 portion Salsa Especial ($105) + 0.3 kg Harina ($30) => Total 135, Unit 135
        var pizza = new Recipe
        {
            Name = "Pizza Especial",
            Yield = 1,
            Ingredients =
            [
                new RecipeIngredient { IngredientId = harina.Id, IngredientName = harina.Name, Quantity = 0.3m, Unit = "kg" }
            ],
            SubRecipes =
            [
                new RecipeSubRecipe { SubRecipeId = salsaEspecial.Id, Quantity = 1m }
            ]
        };
        recipes.Add(pizza);
        Assert.Equal(135m, pizza.UnitCost);

        // Sale of 2 Pizzas should deduct:
        // Direct Harina: 2 * 0.3 = 0.6
        // Via Salsa Especial (2 * 1 / 2 = 1 batch): Tomate 0.5 + Salsa Base (1 * 2 / 4 = 0.5 batch => Tomate 0.5 + Harina 0.1)
        // Total Tomate = 1.0 kg, Total Harina = 0.7 kg (aggregated cleanly)
        var pizzaProduct = new Product { Name = "Pizza Especial", Price = 500m, RecipeId = pizza.Id, IsActive = true };
        products.Add(pizzaProduct);

        var sale = new Sale
        {
            Items = [new SaleItem { ProductId = pizzaProduct.Id, ProductName = pizzaProduct.Name, Price = pizzaProduct.Price, Quantity = 2 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 1000m, ReceivedAmount = 1000m }]
        };
        sales.Add(sale, owner);

        Assert.Equal(19.0m, tomate.CurrentStock);
        Assert.Equal(19.3m, harina.CurrentStock);
        Assert.Equal(2, sale.StockConsumption!.Count);

        // Cancel restores aggregated consumption
        sales.Cancel(sale.Id, "Error", owner);
        Assert.Equal(20m, tomate.CurrentStock);
        Assert.Equal(20m, harina.CurrentStock);

        // Registering a new invoice recalculates all recipes topologically
        RegisterPurchase(invoices, supplier, owner, tomate, qty: 5m, netPrice: 400m);
        Assert.Equal(105m, recipes.GetById(salsaBase.Id)!.UnitCost); // (400 + 20) / 4 = 105
        Assert.Equal(205m, recipes.GetById(salsaEspecial.Id)!.UnitCost); // (210 + 200) / 2 = 205
        Assert.Equal(235m, recipes.GetById(pizza.Id)!.UnitCost); // 205 + 30 = 235

        // Updating subrecipe automatically recalculates parent recipes
        salsaBase.Ingredients[0].Quantity = 2m;
        recipes.Update(salsaBase);
        Assert.Equal(205m, recipes.GetById(salsaBase.Id)!.UnitCost); // (800 + 20) / 4
        Assert.Equal(305m, recipes.GetById(salsaEspecial.Id)!.UnitCost); // (410 + 200) / 2
        Assert.Equal(335m, recipes.GetById(pizza.Id)!.UnitCost); // 305 + 30
    }

    [Fact]
    public void SubRecipes_PreventCycles_BlockDeletionWhileReferenced_AndPropagateUnknownCost()
    {
        var (_, ingredients, _, recipes, products, _, owner) = CreateStack();

        var azafran = new Ingredient { Name = "Azafrán", Unit = "gr", CurrentStock = 0m };
        ingredients.Add(azafran, owner); // No invoice => unknown cost

        var sub = new Recipe
        {
            Name = "Caldo",
            Yield = 2,
            Ingredients = [new RecipeIngredient { IngredientId = azafran.Id, IngredientName = azafran.Name, Quantity = 5m, Unit = "gr" }]
        };
        recipes.Add(sub);
        Assert.True(sub.HasUnknownCost);
        Assert.Equal(0m, sub.UnitCost);

        var parent = new Recipe
        {
            Name = "Risotto",
            Yield = 1,
            SubRecipes = [new RecipeSubRecipe { SubRecipeId = sub.Id, Quantity = 1m }]
        };
        recipes.Add(parent);
        Assert.True(parent.HasUnknownCost);
        var diagnostics = recipes.GetCostDiagnostics(parent);
        Assert.True(diagnostics.HasUnknownCost);
        Assert.NotEmpty(diagnostics.UnknownCostReasons);

        var product = new Product { Name = "Risotto", Price = 1000m, RecipeId = parent.Id };
        products.Add(product);
        Assert.True(products.HasRecipeWithUnknownCost(product));

        // Self-reference rejected
        Assert.Throws<InvalidOperationException>(() =>
        {
            sub.SubRecipes = [new RecipeSubRecipe { SubRecipeId = sub.Id, Quantity = 1m }];
            recipes.Update(sub);
        });

        // Transitive cycle rejected (sub -> parent -> sub)
        Assert.Throws<InvalidOperationException>(() =>
        {
            sub.SubRecipes = [new RecipeSubRecipe { SubRecipeId = parent.Id, Quantity = 1m }];
            recipes.Update(sub);
        });

        // Available subrecipes for `sub` excludes `sub` and `parent`
        Assert.Empty(recipes.GetAvailableSubRecipes(sub.Id));

        // Delete blocked when referenced as subrecipe
        var deleteEx = Assert.Throws<InvalidOperationException>(() => recipes.Delete(sub.Id));
        Assert.Contains("Risotto", deleteEx.Message);
    }

    [Fact]
    public async Task MigrationAndPostgresPersistence_RoundTripWasteAndSubRecipes()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var _ = connection;
        var factory = new SqliteDbContextFactory(connection);

        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        var tenants = new TenantService(factory);
        var users = new TenantUserService(factory);
        var biz = await tenants.CreateBusinessAsync("bistro", "Bistró", TaxCondition.ResponsableInscripto);
        var branch = (await tenants.GetBranchesAsync(biz.Id)).Single();
        var owner = await users.EnsureDefaultOwnerAsync(biz.Id);

        var bridge = new PostgresWorkspaceBridge(factory);
        var storage1 = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(storage1, biz.Id, branch.Id);

        var recipes = new RecipeService(storage1, new InvoiceService(storage1));
        var harina = storage1.Ingredients.First();
        var child = new Recipe
        {
            Name = "Masa Madre",
            Yield = 4,
            WastePercent = 10m,
            Ingredients = [new RecipeIngredient { IngredientId = harina.Id, IngredientName = harina.Name, Quantity = 1m, Unit = "kg", WastePercent = 5m }]
        };
        recipes.Add(child);

        var parent = new Recipe
        {
            Name = "Pan de Campo",
            Yield = 2,
            WastePercent = 0m,
            SubRecipes = [new RecipeSubRecipe { SubRecipeId = child.Id, Quantity = 2m, WastePercent = 10m }]
        };
        recipes.Add(parent);

        var storage2 = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(storage2, biz.Id, branch.Id);

        var reloadedChild = storage2.Recipes.Single(r => r.Name == "Masa Madre");
        var reloadedParent = storage2.Recipes.Single(r => r.Name == "Pan de Campo");
        Assert.Equal(10m, reloadedChild.WastePercent);
        Assert.Equal(5m, reloadedChild.Ingredients.Single().WastePercent);
        var reloadedSub = Assert.Single(reloadedParent.SubRecipes);
        Assert.Equal(reloadedChild.Id, reloadedSub.SubRecipeId);
        Assert.Equal(2m, reloadedSub.Quantity);
        Assert.Equal(10m, reloadedSub.WastePercent);

        // ResetAll / ResetWorkspace clears RecipeSubRecipes without FK Restrict failure
        storage2.ResetAll(owner);
        var storage3 = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(storage3, biz.Id, branch.Id);
        Assert.Empty(storage3.Recipes);
    }
}
