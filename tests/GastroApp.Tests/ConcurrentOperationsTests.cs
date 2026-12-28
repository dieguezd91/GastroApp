using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

/// <summary>Several terminals share one tenant workspace: no sale, stock movement or cash movement may be lost.</summary>
public class ConcurrentOperationsTests
{
    private const int Terminals = 4;
    private const decimal InitialStock = 1_000_000m;

    private static Task RunTerminals(DataStorageService storage, int operations, Action<Terminal> operate) =>
        Task.WhenAll(Enumerable.Range(0, Terminals).Select(_ => Task.Factory.StartNew(() =>
        {
            var terminal = Terminal.Create(storage);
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
        var (product, ingredient) = Terminal.AddProductWithRecipe(storage, InitialStock);
        storage.OpenCashRegister(0m);

        await RunTerminals(storage, operations, terminal =>
        {
            terminal.Sales.Add(Terminal.NewCashSale(product), actor);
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
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var storage = await database.InitializeAsync();
        var (product, ingredient) = Terminal.AddProductWithRecipe(storage, InitialStock);
        var actor = storage.Users.Single();
        storage.OpenCashRegister(0m);

        await RunTerminals(storage, operations, terminal => terminal.Sales.Add(Terminal.NewCashSale(product), actor));

        var reloaded = database.Reload();
        Assert.Equal(total, reloaded.Sales.Count);
        Assert.Equal(InitialStock - total, reloaded.Ingredients.Single(i => i.Id == ingredient.Id).CurrentStock);
        Assert.Equal(total, reloaded.StockMovements.Count(m => m.IngredientId == ingredient.Id));
        Assert.Equal(total * product.Price, reloaded.GetExpectedCash(reloaded.CurrentCashRegister!.Id));
    }
}
