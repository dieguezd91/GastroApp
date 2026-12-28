using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GastroApp.Tests;

/// <summary>Several terminals share one tenant workspace: no sale, stock movement or cash movement may be lost.</summary>
public class ConcurrentOperationsTests
{
    private const int Terminals = 4;
    private const decimal InitialStock = 1_000_000m;

    private sealed class NpgsqlFactory(DbContextOptions<GastroDbContext> options) : IDbContextFactory<GastroDbContext>
    {
        public GastroDbContext CreateDbContext() => new(options);
    }

    private sealed record Terminal(SaleService Sales, IngredientService Ingredients, CashRegisterService Cash);

    // Each circuit owns its services; only the workspace is shared.
    private static Terminal CreateTerminal(DataStorageService storage)
    {
        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        var recipes = new RecipeService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        invoices.SetRecipeService(recipes);
        var sales = new SaleService(storage);
        sales.SetRecipeService(recipes);
        sales.SetIngredientService(ingredients);
        return new Terminal(sales, ingredients, new CashRegisterService(storage, sales));
    }

    private static (Product Product, Ingredient Ingredient) PrepareCatalog(DataStorageService storage)
    {
        var ingredient = new Ingredient { Id = storage.GetNextIngredientId(), Name = "Insumo concurrente", Unit = "kg", IsActive = true, CurrentStock = InitialStock };
        storage.Ingredients.Add(ingredient);
        var recipe = new Recipe
        {
            Id = storage.GetNextRecipeId(), Name = "Receta concurrente", Yield = 1,
            Ingredients = [new RecipeIngredient { IngredientId = ingredient.Id, Quantity = 1m, Unit = "kg" }]
        };
        storage.Recipes.Add(recipe);
        var product = new Product { Id = storage.GetNextProductId(), Name = "Producto concurrente", Price = 100m, IsActive = true, RecipeId = recipe.Id };
        storage.Products.Add(product);
        return (product, ingredient);
    }

    private static Sale NewCashSale(Product product) => new()
    {
        ClientOperationId = Guid.NewGuid(),
        Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
        Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = product.Price, ReceivedAmount = product.Price }]
    };

    private static Task RunTerminals(DataStorageService storage, int operations, Action<Terminal> operate) =>
        Task.WhenAll(Enumerable.Range(0, Terminals).Select(_ => Task.Factory.StartNew(() =>
        {
            var terminal = CreateTerminal(storage);
            for (var i = 0; i < operations; i++)
            {
                operate(terminal);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

    [Fact]
    public async Task ConcurrentSalesAndWaste_KeepStockLedgerAndCashConsistent()
    {
        const int operations = 300;
        const int total = Terminals * operations;
        var storage = DataStorageService.CreatePostgresBacked();
        var actor = new User { Id = storage.GetNextUserId(), Username = "duenio", PasswordHash = "hash", Role = UserRole.Owner, IsActive = true };
        storage.Users.Add(actor);
        var (product, ingredient) = PrepareCatalog(storage);
        storage.OpenCashRegister(0m);

        await RunTerminals(storage, operations, terminal =>
        {
            terminal.Sales.Add(NewCashSale(product), actor);
            terminal.Ingredients.RegisterWaste(ingredient.Id, 1m, WasteCategory.Otro, "Prueba", actor);
        });

        Assert.Equal(total, storage.Sales.Count);
        Assert.Equal(total, storage.Sales.Select(s => s.Id).Distinct().Count());
        Assert.Equal(InitialStock - 2 * total, ingredient.CurrentStock);
        Assert.Equal(2 * total, storage.StockMovements.Count);
        Assert.Equal(total * product.Price, storage.GetExpectedCash(storage.CurrentCashRegister!.Id));
    }

    [PostgresFact]
    public async Task ConcurrentSales_ArePersistedCompletelyInPostgres()
    {
        const int operations = 10;
        const int total = Terminals * operations;
        var connectionString = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ServerConnectionString)
        {
            Database = $"gastroapp_test_{Guid.NewGuid():N}"
        }.ConnectionString;
        var factory = new NpgsqlFactory(new DbContextOptionsBuilder<GastroDbContext>().UseNpgsql(connectionString).Options);
        await using var db = factory.CreateDbContext();
        try
        {
            await db.Database.MigrateAsync();
            var tenants = new TenantService(factory);
            var business = await tenants.CreateBusinessAsync("principal", "Casa central", cancellationToken: CancellationToken.None);
            var branch = (await tenants.GetBranchesAsync(business.Id)).Single();
            await new TenantUserService(factory).EnsureDefaultOwnerAsync(business.Id);
            var bridge = new PostgresWorkspaceBridge(factory);
            var storage = DataStorageService.CreatePostgresBacked();
            await bridge.InitializeWorkspaceAsync(storage, business.Id, branch.Id);
            var (product, ingredient) = PrepareCatalog(storage);
            var actor = storage.Users.Single();
            storage.OpenCashRegister(0m);

            await RunTerminals(storage, operations, terminal => terminal.Sales.Add(NewCashSale(product), actor));

            var reloaded = DataStorageService.CreatePostgresBacked();
            bridge.LoadTenantWorkspace(reloaded, business.Id, branch.Id);
            Assert.Equal(total, reloaded.Sales.Count);
            Assert.Equal(InitialStock - total, reloaded.Ingredients.Single(i => i.Id == ingredient.Id).CurrentStock);
            Assert.Equal(total, reloaded.StockMovements.Count(m => m.IngredientId == ingredient.Id));
            Assert.Equal(total * product.Price, reloaded.GetExpectedCash(reloaded.CurrentCashRegister!.Id));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }
}
