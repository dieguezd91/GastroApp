using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

/// <summary>Accounts paid in parts, tips, tables that move, and products taken out of a sent order.</summary>
public partial class AccountServiceTests
{
    private static List<SalePayment> Pay(PaymentMethod method, decimal amount, decimal tip = 0m) =>
        [new() { PaymentMethod = method, Amount = amount, ReceivedAmount = method == PaymentMethod.Cash ? amount : null, TipAmount = tip }];

    private static decimal Collected(Setup s, PaymentMethod method) =>
        new CashRegisterService(new FixedStorage(s.Storage), s.Sales).GetPaymentSummary(s.Storage.CurrentCashRegister!.Id).Rows.Single(r => r.Method == method).NetAmount!.Value;

    [Fact]
    public async Task EqualParts_EnterTheRegisterOnce_AndEndInOneSale()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round(quantity: 3));
        var id = (await s.AccountAsync()).Account.Id;
        Task Part(Guid operation, List<SalePayment> payments) => s.Accounts.PayOnAccountAsync(id, operation, payments, s.Owner, database.BranchId);

        var first = Guid.NewGuid();
        await Part(first, Pay(PaymentMethod.Cash, 100m));
        await Part(first, Pay(PaymentMethod.Cash, 100m));
        // Edited after an attempt that was stored: it is not confirmed as if the new amount had been registered.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Part(first, Pay(PaymentMethod.Cash, 50m)));
        await Part(Guid.NewGuid(), Pay(PaymentMethod.CreditCard, 100m, tip: 15m));

        var view = await s.AccountAsync();
        Assert.Equal((300m, 100m, 100m), (view.Total, view.Due, s.Cash));
        Assert.Equal(200m, database.Reload().AccountPayments.Sum(p => p.Amount));
        // The last part charges the account instead of being one more part.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Part(Guid.NewGuid(), Pay(PaymentMethod.Cash, 100m)));
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Accounts.CloseAsync(id, s.Owner, database.BranchId));
        // Nobody can take their products with what the others paid.
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Charge(AccountService.PrepareCharge(view, new Dictionary<int, int> { [view.Lines.Single().Id] = 1 })));

        var charge = AccountService.PrepareCharge(view);
        var last = Pay(PaymentMethod.Cash, 100m);
        var sale = await s.Accounts.ChargeAsync(charge, last, s.Owner, null, database.BranchId);
        Assert.Equal(sale.Id, (await s.Accounts.ChargeAsync(charge, last, s.Owner, null, database.BranchId)).Id);

        Assert.Equal((300m, 200m, 15m), (sale.Total, s.Cash, sale.Payments.Sum(p => p.TipAmount)));
        Assert.Equal((200m, 100m), (Collected(s, PaymentMethod.Cash), Collected(s, PaymentMethod.CreditCard)));
        Assert.Equal(new WaiterTips("mozo1", 15m), Assert.Single((await s.SalonAsync()).Tips));
        var reloaded = database.Reload();
        Assert.All(reloaded.AccountPayments, p => Assert.Equal(sale.Id, p.SaleId));
        Assert.Equal(15m, reloaded.Sales.Single().Payments.Sum(p => p.TipAmount));

        // Cancelling the sale gives back all the cash, whenever it came in.
        s.Sales.Cancel(sale.Id, "prueba", s.Owner);
        Assert.Equal((0m, 0m), (s.Cash, Collected(s, PaymentMethod.Cash)));
        view = await s.AccountAsync();
        Assert.Equal((300m, 0), (view.Due, view.Payments.Count));
    }

    [Fact]
    public async Task APaymentOnAccount_CanBeVoided_OnlyBySomebodyWhoCancelsSales()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var order = await s.Send(s.Round());
        var id = (await s.AccountAsync()).Account.Id;
        await s.Accounts.PayOnAccountAsync(id, Guid.NewGuid(), Pay(PaymentMethod.Cash, 150m), s.Owner, database.BranchId);

        // Something was removed after paying: the difference has to be given back.
        await s.Orders.RemoveUnitsAsync(order.Id, order.Lines[0].Id, 1, "No hay más", s.Owner, null, database.BranchId);
        var view = await s.AccountAsync();
        Assert.Equal(-50m, view.Due);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            s.Accounts.ChargeAsync(AccountService.PrepareCharge(view), [], s.Owner, null, database.BranchId));

        Assert.Throws<UnauthorizedAccessException>(() => s.Sales.VoidAccountPayment(view.Payments[0].Id, s.Waiter));
        await s.Accounts.VoidPaymentAsync(view.Payments[0].Id, s.Owner, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Accounts.VoidPaymentAsync(view.Payments[0].Id, s.Owner, null));

        Assert.Equal((0m, 0m, 100m), (s.Cash, Collected(s, PaymentMethod.Cash), (await s.AccountAsync()).Due));
        await s.ChargeAllAsync();
        Assert.Equal(100m, s.Cash);
    }

    [Fact]
    public async Task APaymentOnAccount_CountsInTheRegisterThatReceivedIt()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round());
        var id = (await s.AccountAsync()).Account.Id;
        await s.Accounts.PayOnAccountAsync(id, Guid.NewGuid(), Pay(PaymentMethod.Transfer, 50m), s.Owner, database.BranchId);
        var morning = s.Storage.CurrentCashRegister!;
        (morning.IsOpen, morning.CloseDate) = (false, BusinessClock.Now);
        s.Storage.OpenCashRegister(0m);
        await s.Accounts.ChargeAsync(AccountService.PrepareCharge(await s.AccountAsync()), Pay(PaymentMethod.Transfer, 150m), s.Owner, null, database.BranchId);

        var cash = new CashRegisterService(new FixedStorage(s.Storage), s.Sales);
        Assert.Equal((50m, 150m), (cash.GetPaymentSummary(morning.Id).NetTotal, cash.GetPaymentSummary(s.Storage.CurrentCashRegister!.Id).NetTotal));
    }

    [Fact]
    public async Task TipsOfAPaymentOnAccount_StayInTheDayTheyWereReceived()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round());
        var id = (await s.AccountAsync()).Account.Id;
        await s.Accounts.PayOnAccountAsync(id, Guid.NewGuid(), Pay(PaymentMethod.CreditCard, 50m, tip: 10m), s.Owner, database.BranchId);
        s.Storage.AccountPayments.Single().Date = BusinessClock.Now.AddDays(-2);
        await s.Accounts.ChargeAsync(AccountService.PrepareCharge(await s.AccountAsync()), Pay(PaymentMethod.CreditCard, 150m, tip: 5m), s.Owner, null, database.BranchId);

        Assert.Equal(5m, Assert.Single((await s.SalonAsync()).Tips).Amount);
    }

    [Fact]
    public async Task Tips_AreNeverRegisteredInCash()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round());
        var charge = AccountService.PrepareCharge(await s.AccountAsync());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            s.Accounts.ChargeAsync(charge, Pay(PaymentMethod.Cash, 200m, tip: 10m), s.Owner, null, database.BranchId));
        var sale = await s.Accounts.ChargeAsync(charge, Pay(PaymentMethod.DebitCard, 200m, tip: 10m), s.Owner, null, database.BranchId);
        Assert.Equal((200m, 0m), (sale.Total, s.Cash));
    }

    [Fact]
    public async Task RemovedUnits_LeaveTheBill_ReturnTheirStock_AndTellTheKitchen()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var order = await s.Send(s.Round(quantity: 3));
        var line = order.Lines[0].Id;
        Task<Order> Remove(int quantity, User actor, User? supervisor = null) =>
            s.Orders.RemoveUnitsAsync(order.Id, line, quantity, "Demora", actor, supervisor, database.BranchId);
        async Task<Order> InKitchenAsync() => Assert.Single((await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders);

        Assert.Equal(200m, (await Remove(1, s.Waiter)).Total);
        Assert.Equal((200m, Stock - 2m), ((await s.AccountAsync()).Due, s.Ingredient.CurrentStock));
        await Assert.ThrowsAsync<OrderRejectedException>(() => Remove(3, s.Waiter));

        // Started: the waiter needs a supervisor, and what was prepared is waste.
        await s.Orders.SetPreparationAsync(order.Id, "Cocina", PreparationStatus.InPreparation, s.Owner, database.BranchId);
        await Assert.ThrowsAsync<OrderRejectedException>(() => Remove(1, s.Waiter));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Remove(1, s.Waiter, s.Waiter));
        await Remove(1, s.Waiter, s.Owner);
        Assert.Equal(Stock - 2m, s.Ingredient.CurrentStock);
        Assert.Equal(1, s.Movements.Count(t => t == StockMovementType.Waste));

        // The screen showed one unit removed, not two.
        await Assert.ThrowsAsync<OrderRejectedException>(() =>
            s.Orders.SetPreparationAsync(order.Id, "Cocina", PreparationStatus.CancellationSeen, s.Owner, database.BranchId, removed: 1));
        await s.Orders.SetPreparationAsync(order.Id, "Cocina", PreparationStatus.CancellationSeen, s.Owner, database.BranchId, removed: 2);
        var seen = (await InKitchenAsync()).Lines.Single();
        Assert.Equal((2, PreparationStatus.InPreparation), (seen.RemovedSeenQuantity, seen.Status));

        // Without products there is no order left, and its stock is given back only once.
        Assert.Equal(OrderStatus.Cancelled, (await Remove(1, s.Owner)).Status);
        Assert.Equal((0m, Stock - 2m), ((await s.AccountAsync()).Total, s.Ingredient.CurrentStock));
        Assert.Equal(3m, s.Storage.StockMovements.Where(m => m.Type == StockMovementType.SaleCancellationReturn).Sum(m => m.Quantity));
    }

    [Fact]
    public async Task ChargedUnits_AreNotRemoved()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var order = await s.Send(s.Round());
        await s.Charge(AccountService.PrepareCharge(await s.AccountAsync(), new Dictionary<int, int> { [order.Lines[0].Id] = 1 }));

        Task Remove(int quantity) => s.Orders.RemoveUnitsAsync(order.Id, order.Lines[0].Id, quantity, "Otro", s.Owner, null, database.BranchId);
        await Assert.ThrowsAsync<OrderRejectedException>(() => Remove(2));
        await Remove(1);

        var view = await s.AccountAsync();
        Assert.Equal((100m, 0m, true), (view.Total, view.Due, view.IsSettled));
        await Assert.ThrowsAsync<OrderRejectedException>(() => Remove(1));
    }

    [Fact]
    public async Task AnAccount_MovesToAFreeTable()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round("4"));
        var id = (await s.AccountAsync()).Account.Id;
        await s.Send(s.Round("5"));

        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Accounts.MoveAsync(id, "5", s.Waiter, database.BranchId));
        await s.Accounts.MoveAsync(id, " 6 ", s.Waiter, database.BranchId);
        // A device that still shows the old table sends its round to the same people; a new one there is another account.
        await s.Send(s.Round("4", 1, accountId: id));
        await s.Send(s.Round("4", 1));

        var accounts = (await s.SalonAsync()).Accounts;
        Assert.Equal(3, accounts.Count);
        var moved = accounts.Single(a => a.Account.Id == id);
        Assert.Equal(("6", 300m), (moved.Account.Name, moved.Total));
        Assert.All(moved.Orders, o => Assert.Equal("6", o.Reference));
    }

    [PostgresFact]
    public async Task OnPostgres_APartAndTheWholeAccountAtOnce_NeverChargeMoreThanItOwes()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round());
        var view = await s.AccountAsync();

        async Task<bool> TryAsync(Func<Task> action)
        {
            try { await action(); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => TryAsync(() => i % 2 == 0
            ? s.Accounts.PayOnAccountAsync(view.Account.Id, Guid.NewGuid(), Pay(PaymentMethod.Cash, 150m), s.Owner, database.BranchId)
            : s.Accounts.ChargeAsync(AccountService.PrepareCharge(view), Pay(PaymentMethod.Cash, 200m), s.Owner, null, database.BranchId)))));

        Assert.Equal(1, results.Count(ok => ok));
        Assert.Contains(s.Cash, new[] { 150m, 200m });
        Assert.Equal(s.Cash, database.Reload().CashMovements.Sum(m => m.Amount));
    }
}
