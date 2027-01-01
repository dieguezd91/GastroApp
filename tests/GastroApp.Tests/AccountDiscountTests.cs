using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

/// <summary>The discount of an account lasts until it is paid, however many payments that takes.</summary>
public partial class AccountServiceTests
{
    private static Task SetDiscountAsync(Setup s, int accountId, DiscountType type, decimal value, User? actor = null, User? supervisor = null) =>
        s.Accounts.SetDiscountAsync(accountId, type, value, actor ?? s.Owner, supervisor, s.Database.BranchId);

    private static User AddCashier(Setup s)
    {
        var cashier = new User { Id = s.Storage.GetNextUserId(), BusinessId = s.Database.BusinessId, Username = "caja1", PasswordHash = "hash", Role = UserRole.Employee, IsActive = true };
        s.Storage.Users.Add(cashier);
        s.Storage.BusinessSettings.Operational!.RequireSupervisorPinForDiscounts = true;
        s.Storage.BusinessSettings.Operational.MaxCashierDiscountPercent = 10m;
        return cashier;
    }

    [Fact]
    public async Task ADiscount_StaysBetweenPartialPayments_AndReachesTheSale()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round(quantity: 3));
        var id = (await s.AccountAsync()).Account.Id;
        Task Part(decimal amount) => s.Accounts.PayOnAccountAsync(id, Guid.NewGuid(), Pay(PaymentMethod.Cash, amount), s.Owner, database.BranchId);

        await SetDiscountAsync(s, id, DiscountType.Percentage, 10m);
        await Part(100m);
        // Every read comes from the database, like another register or the same one later.
        Assert.Equal((300m, 170m), ((await s.AccountAsync()).Total, (await s.AccountAsync()).Due));
        // It would cover everything that is left after the discount.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Part(170m));
        await Part(100m);

        // A later round has it too.
        await s.Send(s.Round(quantity: 1));
        var view = await s.AccountAsync();
        Assert.Equal(160m, view.Due);
        var sale = await s.Accounts.ChargeAsync(AccountService.PrepareCharge(view), Pay(PaymentMethod.Cash, 160m), s.Owner, null, database.BranchId);
        Assert.Equal((360m, 40m, 360m), (sale.Total, sale.DiscountAmount, s.Cash));
        Assert.Equal((0m, true), ((await s.AccountAsync()).Due, (await s.AccountAsync()).IsSettled));
        await Assert.ThrowsAsync<OrderRejectedException>(() => SetDiscountAsync(s, id, DiscountType.Percentage, 5m));
    }

    [Fact]
    public async Task AFixedDiscount_IsSharedByProduct_AndGivenOnlyOnce()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var order = await s.Send(s.Round(quantity: 3));
        var id = (await s.AccountAsync()).Account.Id;
        await SetDiscountAsync(s, id, DiscountType.Fixed, 50m);
        async Task<Sale> ChargeUnitAsync() => await s.Charge(AccountService.PrepareCharge(await s.AccountAsync(), new Dictionary<int, int> { [order.Lines[0].Id] = 1 }));

        var first = await ChargeUnitAsync();
        Assert.Equal((83.34m, 166.66m), (first.Total, (await s.AccountAsync()).Due));
        await ChargeUnitAsync();
        await ChargeUnitAsync();
        Assert.Equal((250m, 0m), (s.Cash, (await s.AccountAsync()).Due));

        // Cancelling a sale gives its part of the discount back.
        s.Sales.Cancel(first.Id, "prueba", s.Owner);
        Assert.Equal(83.34m, (await s.AccountAsync()).Due);
        await s.ChargeAllAsync();
        Assert.Equal(250m, s.Cash);

        // It was used: a new round pays full price, and can have its own.
        await s.Send(s.Round(quantity: 1));
        Assert.Equal(100m, (await s.AccountAsync()).Due);
        await SetDiscountAsync(s, id, DiscountType.Fixed, 20m);
        Assert.Equal(80m, (await s.AccountAsync()).Due);
        await SetDiscountAsync(s, id, DiscountType.None, 0m);
        Assert.Equal(100m, (await s.AccountAsync()).Due);
    }

    [Fact]
    public async Task AFixedDiscount_NeverExceedsWhatIsLeft()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var order = await s.Send(s.Round());
        var id = (await s.AccountAsync()).Account.Id;
        await Assert.ThrowsAsync<OrderRejectedException>(() => SetDiscountAsync(s, id, DiscountType.Fixed, 201m));
        await Assert.ThrowsAsync<OrderRejectedException>(() => SetDiscountAsync(s, id, DiscountType.Percentage, 101m));
        await SetDiscountAsync(s, id, DiscountType.Fixed, 150m);

        await s.Orders.RemoveUnitsAsync(order.Id, order.Lines[0].Id, 1, "No hay más", s.Owner, null, database.BranchId);
        var view = await s.AccountAsync();
        Assert.Equal(0m, view.Due);
        Assert.Equal(0m, (await s.Accounts.ChargeAsync(AccountService.PrepareCharge(view), [], s.Owner, null, database.BranchId)).Total);
        Assert.True((await s.AccountAsync()).IsSettled);
    }

    [Fact]
    public async Task AChargeWithAnotherDiscount_IsRefused_ButRepeatingARegisteredOneIsNot()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round());
        var view = await s.AccountAsync();
        var old = AccountService.PrepareCharge(view);
        await SetDiscountAsync(s, view.Account.Id, DiscountType.Fixed, 20m);

        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Charge(old));
        var charge = AccountService.PrepareCharge(await s.AccountAsync());
        var sale = await s.Charge(charge);
        Assert.Equal(sale.Id, (await s.Charge(charge)).Id);
        Assert.Equal(180m, s.Cash);
    }

    [Fact]
    public async Task ADiscountOverTheLimit_AsksForTheSupervisorOnce()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var cashier = AddCashier(s);
        var order = await s.Send(s.Round());
        var id = (await s.AccountAsync()).Account.Id;
        async Task<Sale> ChargeUnitAsync(decimal amount) => await s.Accounts.ChargeAsync(
            AccountService.PrepareCharge(await s.AccountAsync(), new Dictionary<int, int> { [order.Lines[0].Id] = 1 }), Pay(PaymentMethod.Cash, amount), cashier, null, database.BranchId);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => SetDiscountAsync(s, id, DiscountType.Percentage, 10m, s.Waiter));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => SetDiscountAsync(s, id, DiscountType.Percentage, 50m, cashier));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => SetDiscountAsync(s, id, DiscountType.Percentage, 50m, cashier, cashier));
        Assert.Equal(200m, (await s.AccountAsync()).Due);

        await SetDiscountAsync(s, id, DiscountType.Percentage, 50m, cashier, s.Owner);
        Assert.Equal(s.Owner.Id, (await ChargeUnitAsync(50m)).DiscountAuthorizedByUserId);

        // Lowering it within the limit needs nobody, and no longer names the supervisor.
        await SetDiscountAsync(s, id, DiscountType.Percentage, 10m, cashier);
        Assert.Null((await s.AccountAsync()).Account.DiscountAuthorizedByUserId);
        Assert.Null((await ChargeUnitAsync(90m)).DiscountAuthorizedByUserId);
        Assert.Equal(140m, s.Cash);
    }

    [Fact]
    public async Task TheDiscountOfASupervisor_IsChargedByACashierWithoutPin()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var cashier = AddCashier(s);
        await s.Send(s.Round());
        var id = (await s.AccountAsync()).Account.Id;
        await SetDiscountAsync(s, id, DiscountType.Percentage, 50m, s.Owner);

        var sale = await s.Accounts.ChargeAsync(AccountService.PrepareCharge(await s.AccountAsync()), Pay(PaymentMethod.Cash, 100m), cashier, null, database.BranchId);
        Assert.Equal((100m, s.Owner.Id), (sale.Total, sale.DiscountAuthorizedByUserId));
    }
}
