using GastroApp.Models;
using GastroApp.Services;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Tests;

/// <summary>Accounts of the dining room: every round ends in one, the stock leaves once, and nothing is charged twice.</summary>
public partial class AccountServiceTests
{
    private const decimal Stock = 20m;

    private sealed class FixedStorage(DataStorageService storage) : ITenantStorageAccessor
    {
        public DataStorageService GetCurrent() => storage;
        public void RequireModuleAccess(AppModule? requiredModule = null) { }
    }

    private sealed record Setup(WorkspaceTestDatabase Database, DataStorageService Storage, OrderService Orders, AccountService Accounts,
        SaleService Sales, User Waiter, User Owner, Product Product, Ingredient Ingredient)
    {
        public OrderRequest Round(string table = "4", int quantity = 2, bool told = false, int? accountId = null) =>
            new(Guid.NewGuid(), table, null, Waiter.Id, Database.BranchId, 0, told, [new OrderLineRequest(Product.Id, quantity, null, null)], accountId, 3);

        public Task<Order> Send(OrderRequest order) => Orders.SubmitAsync(order, Waiter, Database.BranchId);
        public Task<SalonView> SalonAsync() => Accounts.GetSalonAsync(Waiter, Database.BranchId);
        public async Task<AccountView> AccountAsync() => Assert.Single((await SalonAsync()).Accounts);

        public Task<Sale> Charge(Sale charge) => Accounts.ChargeAsync(charge,
            [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = charge.Total, ReceivedAmount = charge.Total }], Owner, null, Database.BranchId);

        public async Task<Sale> ChargeAllAsync() => await Charge(AccountService.PrepareCharge(await AccountAsync()));
        public decimal Cash => Storage.GetExpectedCash(Storage.CurrentCashRegister!.Id);
        public IEnumerable<StockMovementType> Movements => Storage.StockMovements.Where(m => m.OrderLineId != null).Select(m => m.Type);
    }

    // The product uses one unit of the ingredient and costs 100.
    private static async Task<Setup> PrepareAsync(WorkspaceTestDatabase database)
    {
        var storage = await database.InitializeAsync();
        var owner = storage.Users.Single();
        var waiter = new User { Id = storage.GetNextUserId(), BusinessId = database.BusinessId, Username = "mozo1", PasswordHash = "hash", Role = UserRole.Waiter, IsActive = true };
        storage.Users.Add(waiter);
        var (product, ingredient) = Terminal.AddProductWithRecipe(storage, Stock);
        storage.OpenCashRegister(0m);
        storage.SaveToFile();
        var accessor = new FixedStorage(storage);
        var store = new PostgresOrderStore(database);
        var sales = new SaleService(accessor, new RecipeService(accessor), new IngredientService(accessor));
        var accounts = new AccountService(accessor, store, sales);
        return new Setup(database, storage, new OrderService(accessor, store, accounts, sales), accounts, sales, waiter, owner, product, ingredient);
    }

    [Fact]
    public async Task ATable_IsServedAndCharged()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);

        await s.Send(s.Round("Barra 1"));
        await s.Send(s.Round("barra 1 ", 1));

        var account = await s.AccountAsync();
        Assert.Equal((2, 300m, 300m, 3, "mozo1"), (account.Orders.Count, account.Total, account.Due, account.Account.Guests, account.Account.WaiterUsername));
        Assert.Equal(Stock - 3m, s.Ingredient.CurrentStock);
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Accounts.CloseAsync(account.Account.Id, s.Waiter, database.BranchId));

        // Later catalog changes do not alter what was ordered.
        s.Product.Price = 999m;
        s.Product.IsActive = false;
        await s.ChargeAllAsync();

        Assert.Equal((300m, Stock - 3m), (s.Cash, s.Ingredient.CurrentStock));
        Assert.Equal(0m, (await s.AccountAsync()).Due);
        var reloaded = database.Reload();
        Assert.Equal(account.Account.Id, Assert.Single(reloaded.Sales).AccountId);
        Assert.All(reloaded.Sales[0].Items, i => Assert.NotNull(i.OrderLineId));
        Assert.Equal(Stock - 3m, reloaded.Ingredients.Single(i => i.Id == s.Ingredient.Id).CurrentStock);

        await s.Accounts.CloseAsync(account.Account.Id, s.Waiter, database.BranchId);
        Assert.Empty((await s.SalonAsync()).Accounts);
    }

    [Fact]
    public async Task NothingIsChargedTwice()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round());
        var view = await s.AccountAsync();
        var charge = AccountService.PrepareCharge(view);
        charge.Items[0].Quantity = 1;

        var first = await s.Charge(charge);
        var again = await s.Charge(charge);

        Assert.Equal(first.Id, again.Id);
        Assert.Equal(100m, (await s.AccountAsync()).Due);
        // Another register still showing the whole account.
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Charge(AccountService.PrepareCharge(view)));
        Assert.Equal(100m, s.Cash);
        await s.ChargeAllAsync();
        Assert.Equal(200m, s.Cash);

        // Only the salon charges accounts.
        Assert.Throws<InvalidOperationException>(() => s.Sales.Add(AccountService.PrepareCharge(view), s.Owner));
    }

    [Fact]
    public async Task ACancelledOrder_ReturnsItsStock_OrBecomesWasteOnceStarted()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);

        var untouched = await s.Send(s.Round());
        await s.Orders.CancelAsync(untouched.Id, s.Waiter, database.BranchId);
        Assert.Equal(Stock, s.Ingredient.CurrentStock);

        var started = await s.Send(s.Round());
        await s.Orders.SetPreparationAsync(started.Id, "Cocina", PreparationStatus.InPreparation, s.Owner, database.BranchId);
        await s.Orders.CancelAsync(started.Id, s.Owner, database.BranchId);

        Assert.Equal(Stock - 2m, s.Ingredient.CurrentStock);
        Assert.Equal([StockMovementType.SaleConsumption, StockMovementType.SaleCancellationReturn,
            StockMovementType.SaleConsumption, StockMovementType.SaleCancellationReturn, StockMovementType.Waste], s.Movements);
        Assert.Equal(0m, (await s.AccountAsync()).Total);

        var paid = await s.Send(s.Round());
        await s.ChargeAllAsync();
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Orders.CancelAsync(paid.Id, s.Owner, database.BranchId));
    }

    [Fact]
    public async Task CancellingTheSale_LeavesTheAccountUnpaid_AndDoesNotReturnTheStock()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round());
        var sale = await s.ChargeAllAsync();
        await s.Accounts.CloseAsync((await s.AccountAsync()).Account.Id, s.Waiter, database.BranchId);

        s.Sales.Cancel(sale.Id, "Se cobró con otro medio", s.Owner);

        var account = await s.AccountAsync();
        Assert.NotNull(account.Account.ClosedAtUtc);
        Assert.Equal((200m, 0m, Stock - 2m), (account.Due, s.Cash, s.Ingredient.CurrentStock));
        await s.ChargeAllAsync();
        Assert.Equal(200m, s.Cash);
        Assert.Empty((await s.SalonAsync()).Accounts);
    }

    [Fact]
    public async Task AnOrderForAClosedAccount_WaitsForSomebodyToDecide()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round());
        var closed = (await s.AccountAsync()).Account;
        await s.ChargeAllAsync();
        await s.Accounts.CloseAsync(closed.Id, s.Waiter, database.BranchId);

        var late = await s.Send(s.Round(accountId: closed.Id, told: true));

        var salon = await s.SalonAsync();
        Assert.Empty(salon.Accounts);
        Assert.Equal(late.Id, Assert.Single(salon.Unassigned).Id);
        await s.Accounts.AssignAsync(late.Id, s.Owner, database.BranchId);
        Assert.Empty((await s.SalonAsync()).Unassigned);
        Assert.Equal(200m, (await s.AccountAsync()).Due);
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Accounts.AssignAsync(late.Id, s.Owner, database.BranchId));
    }

    [Fact]
    public async Task WithoutStock_ANewOrderIsRefused_ButOneAlreadyServedCounts()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        s.Ingredient.CurrentStock = 1m;

        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Send(s.Round()));
        Assert.Empty((await s.SalonAsync()).Accounts);
        await s.Send(s.Round(told: true));

        Assert.Equal(-1m, s.Ingredient.CurrentStock);
        Assert.Equal(200m, (await s.ChargeAllAsync()).Total);
    }

    [Fact]
    public async Task PendingStock_IsAppliedLater_AndOnlyOnce()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round());
        // As if the server had stopped after moving the stock and before writing it down.
        await using (var db = database.CreateDbContext())
            await db.Orders.ExecuteUpdateAsync(row => row.SetProperty(o => o.StockSettledAtUtc, (DateTime?)null));

        await s.Orders.GetKitchenAsync(s.Owner, database.BranchId);

        Assert.Equal(Stock - 2m, s.Ingredient.CurrentStock);
        await using var check = database.CreateDbContext();
        Assert.NotNull((await check.Orders.SingleAsync()).StockSettledAtUtc);
    }

    [PostgresFact]
    public async Task ConcurrentRoundsAndCharges_KeepOneAccountAndOneSale()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var s = await PrepareAsync(database);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => s.Send(s.Round(quantity: 1)))));
        var view = await s.AccountAsync();
        Assert.Equal((8, 800m, Stock - 8m), (view.Orders.Count, view.Due, s.Ingredient.CurrentStock));

        var charges = Enumerable.Range(0, 4).Select(_ => Task.Run(() => s.Charge(AccountService.PrepareCharge(view)))).ToList();
        await Task.WhenAll(charges.Select(c => c.ContinueWith(_ => { })));

        Assert.Single(charges, c => c.IsCompletedSuccessfully);
        Assert.Equal(800m, s.Cash);
        Assert.Single(database.Reload().Sales);
    }

    [Fact]
    public void Sectors_AreWrittenAsText()
    {
        var sectors = DiningSector.Clean(DiningSector.Parse("Salón: 1-12, Barra 1\n\n Vereda : 20,21 , 01\n30"));

        Assert.Equal(["Salón", "Vereda"], sectors.Select(s => s.Name));
        Assert.Equal((14, "12", "30"), (sectors[0].Tables.Count, sectors[0].Tables[11], sectors[0].Tables[13]));
        Assert.Equal("Salón: 1-12, Barra 1, 30\nVereda: 20, 21, 01", DiningSector.Format(sectors));
        Assert.Throws<InvalidOperationException>(() => DiningSector.Clean(DiningSector.Parse("A: 1-3\nB: 2")));
        Assert.Throws<InvalidOperationException>(() => DiningSector.Clean(DiningSector.Parse("A: 1-200\nB: 201-400")));
    }
}
