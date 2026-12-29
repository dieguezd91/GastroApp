using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

/// <summary>Several collection points can have an open cash session at the same time, one per point.</summary>
public class CashPointTests
{
    private const string Bar = "Barra";
    private readonly DataStorageService _storage = DataStorageService.CreatePostgresBacked();
    private readonly User _owner;
    private readonly Product _product;

    public CashPointTests()
    {
        _owner = new User { Id = _storage.GetNextUserId(), Username = "duenio", PasswordHash = "hash", Role = UserRole.Owner, IsActive = true };
        _storage.Users.Add(_owner);
        (_product, _) = Terminal.AddProductWithRecipe(_storage, 100m);
        _storage.BusinessSettings.Operational.CashPoints = [CashRegister.DefaultPointName, Bar];
    }

    private (SaleService Sales, CashRegisterService Cash) Device(string? point = null)
    {
        var terminal = new CashTerminal();
        var ingredients = new IngredientService(_storage, new InvoiceService(_storage));
        var sales = new SaleService(_storage, terminal);
        sales.SetIngredientService(ingredients);
        var cash = new CashRegisterService(_storage, sales, terminal);
        if (point != null) cash.ChoosePoint(point);
        return (sales, cash);
    }

    private static CashCountRequest CountOf(CashRegisterService cash, decimal amount) => new()
    {
        Review = cash.GetCountReview(), Lines = [new CashCountLineInput(amount, 1)], Confirmed = true
    };

    [Fact]
    public void EachPoint_KeepsItsOwnSessionSalesAndClosing()
    {
        var main = Device();
        var bar = Device("barra");
        main.Cash.Open(1000m);
        bar.Cash.Open(500m);
        Assert.Throws<InvalidOperationException>(() => Device(Bar).Cash.Open(1m));

        main.Sales.Add(Terminal.NewCashSale(_product), _owner);
        bar.Sales.Add(Terminal.NewCashSale(_product), _owner);
        bar.Sales.Add(Terminal.NewCashSale(_product), _owner);

        Assert.Equal(1100m, main.Cash.GetExpectedCash(main.Cash.GetCurrent()!.Id));
        Assert.Equal(700m, bar.Cash.GetExpectedCash(bar.Cash.GetCurrent()!.Id));

        var summary = bar.Cash.Close(CountOf(bar.Cash, 700m), _owner);

        Assert.Equal((200m, 2, 700m), (summary.TotalSales, summary.SalesCount, summary.FinalCash));
        Assert.False(bar.Cash.IsOpen());
        Assert.True(main.Cash.IsOpen());
        Assert.Throws<InvalidOperationException>(() => bar.Sales.Add(Terminal.NewCashSale(_product), _owner));
        main.Sales.Add(Terminal.NewCashSale(_product), _owner);
    }

    [Fact]
    public void ReturnedCash_LeavesThePointThatReturnsIt()
    {
        var main = Device();
        var bar = Device(Bar);
        main.Cash.Open(1000m);
        bar.Cash.Open(500m);
        var sale = Terminal.NewCashSale(_product);
        main.Sales.Add(sale, _owner);

        bar.Sales.Cancel(sale.Id, "Pedido repetido", _owner);

        Assert.Equal(1100m, main.Cash.GetExpectedCash(main.Cash.GetCurrent()!.Id));
        Assert.Equal(400m, bar.Cash.GetExpectedCash(bar.Cash.GetCurrent()!.Id));
    }

    [Fact]
    public void APointWithAnOpenSession_CannotBeRemoved_AndItsDevicesFallBackLater()
    {
        var bar = Device(Bar);
        bar.Cash.Open(500m);
        var settings = new BusinessSettingsService(_storage, new RecipeService(_storage, new InvoiceService(_storage)));
        var onlyMain = new BusinessOperationalSettings();

        Assert.Throws<InvalidOperationException>(() => settings.UpdateOperationalSettings(onlyMain, _owner));

        bar.Cash.Close(CountOf(bar.Cash, 500m), _owner);
        settings.UpdateOperationalSettings(onlyMain, _owner);
        Assert.Equal(CashRegister.DefaultPointName, Assert.Single(bar.Cash.GetPoints(), p => p.IsSelected).Name);
        Assert.Throws<InvalidOperationException>(() => bar.Cash.ChoosePoint(Bar));
    }

    [PostgresFact]
    public async Task SeveralDevicesOfOneOperator_SaveTheirCartsAtOnce()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var storage = await database.InitializeAsync();
        var actor = storage.Users.Single();
        actor.BusinessId = database.BusinessId;
        var carts = new PostgresPosCartStore(database);

        for (var round = 0; round < 10; round++)
        {
            using var start = new Barrier(3);
            await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            {
                start.SignalAndWait();
                carts.SaveActiveCart(actor, Terminal.NewCashSale(_product), Guid.NewGuid(), database.BranchId);
            })));
            Assert.Single(carts.GetActiveCart(actor, database.BranchId)!.Cart.Items);
            carts.ClearActiveCart(actor, database.BranchId);
        }
    }

    [PostgresFact]
    public async Task OpenSessionsOfTwoPoints_SurviveARestart()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var storage = await database.InitializeAsync();
        storage.OpenCashRegister(100m);
        storage.OpenCashRegister(200m, Bar);

        var reloaded = database.Reload();

        Assert.Equal((100m, true), (reloaded.RegisterAt(CashRegister.DefaultPointName)!.InitialAmount, reloaded.RegisterAt(CashRegister.DefaultPointName)!.IsOpen));
        Assert.Equal((200m, true), (reloaded.RegisterAt(Bar)!.InitialAmount, reloaded.RegisterAt(Bar)!.IsOpen));
    }
}
