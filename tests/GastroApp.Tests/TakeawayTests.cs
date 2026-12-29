using GastroApp.Models;
using GastroApp.Services;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Tests;

/// <summary>Orders to pick up and deliver: loaded once, prepared, taken by a courier, charged and handed over.</summary>
public partial class AccountServiceTests
{
    private static readonly DeliveryDetails ToAna = new(SalesChannel.Delivery, " Ana ", "+54 9 11 5555-4444", "Mitre 100", "2° B", "Centro",
        ExpectedPayment: PaymentMethod.Cash, PaysWith: 1000m);

    private static TakeawayService TakeawayOf(Setup s)
    {
        s.Storage.BusinessSettings.Operational = new BusinessOperationalSettings { DeliveryZones = [new() { Name = "Centro", Fee = 50m }] };
        return new TakeawayService(new FixedStorage(s.Storage), s.Orders, new PostgresCustomerStore(s.Database));
    }

    private static Task<IReadOnlyList<AccountView>> TakeawayAsync(Setup s) => s.Accounts.GetTakeawayAsync(s.Owner, s.Database.BranchId);

    [Fact]
    public async Task APhoneOrder_IsPreparedDeliveredAndCharged()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        var request = s.Round();

        var order = await takeaway.SubmitAsync(request, ToAna, s.Owner, database.BranchId);
        // The answer was lost: confirming again finds it, and a different order with the same identifier is refused.
        Assert.Equal(order.Id, (await takeaway.SubmitAsync(request, ToAna, s.Owner, database.BranchId)).Id);
        await Assert.ThrowsAsync<OrderRejectedException>(() => takeaway.SubmitAsync(request, ToAna with { Address = "Otra 1" }, s.Owner, database.BranchId));

        var view = Assert.Single(await TakeawayAsync(s));
        Assert.Equal((250m, "Envío · Ana", SalesChannel.Delivery, 1000m), (view.Due, view.Account.Name, view.Orders.Single().Channel, view.Account.PaysWith));
        Assert.Equal(Stock - 2m, s.Ingredient.CurrentStock);
        Assert.Empty((await s.SalonAsync()).Accounts);
        // The kitchen prepares the products, not the delivery.
        Assert.Null(order.Lines.Single(l => l.ProductName == TakeawayService.FeeName).PreparationArea);
        await s.Orders.SetPreparationAsync(order.Id, "Cocina", PreparationStatus.Ready, s.Owner, database.BranchId);
        Assert.Equal(OrderStatus.Ready, (await TakeawayAsync(s)).Single().Orders.Single().Status);

        await s.Accounts.DispatchAsync(view.Account.Id, "Juan", s.Owner, database.BranchId);
        Assert.Empty((await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders);
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Accounts.CompleteAsync(view.Account.Id, s.Owner, database.BranchId));

        var sale = await s.Charge(AccountService.PrepareCharge(view));
        await s.Accounts.CompleteAsync(view.Account.Id, s.Owner, database.BranchId);
        Assert.Equal((250m, 250m, Stock - 2m), (sale.Total, s.Cash, s.Ingredient.CurrentStock));
        Assert.Empty(await TakeawayAsync(s));
        Assert.Empty(await s.Orders.GetActiveAsync(s.Owner, database.BranchId));

        // Cancelling the sale leaves it owed again.
        s.Sales.Cancel(sale.Id, "prueba", s.Owner);
        Assert.Equal(250m, Assert.Single(await TakeawayAsync(s)).Due);
    }

    [Fact]
    public async Task ACancelledDelivery_LeavesTheList_AndReturnsItsStock()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var order = await TakeawayOf(s).SubmitAsync(s.Round(), ToAna, s.Owner, database.BranchId);
        var id = Assert.Single(await TakeawayAsync(s)).Account.Id;
        await s.Accounts.DispatchAsync(id, "Juan", s.Owner, database.BranchId);
        await s.Accounts.DispatchAsync(id, null, s.Owner, database.BranchId);
        Assert.Single((await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders);

        await s.Orders.CancelAsync(order.Id, s.Owner, database.BranchId);

        Assert.Empty(await TakeawayAsync(s));
        Assert.Equal(Stock, s.Ingredient.CurrentStock);
        await using var db = database.CreateDbContext();
        Assert.NotNull((await db.TableAccounts.SingleAsync()).ClosedAtUtc);
    }

    [Fact]
    public async Task ACustomer_IsRecognizedByThePhone_HoweverItIsWritten()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        await takeaway.SubmitAsync(s.Round(quantity: 1), ToAna, s.Owner, database.BranchId);

        var found = await takeaway.FindCustomerAsync("011 5555 4444", s.Owner);
        Assert.Equal(("Ana", "Mitre 100", "Centro"), (found?.Name, found?.Address, found?.Zone));
        Assert.Null(await takeaway.FindCustomerAsync("15", s.Owner));

        // Picking up does not erase the address, and two people with the same name are two orders.
        await takeaway.SubmitAsync(s.Round(quantity: 1), new DeliveryDetails(SalesChannel.Pickup, "Ana", "1155554444"), s.Owner, database.BranchId);
        await takeaway.SubmitAsync(s.Round(quantity: 1), new DeliveryDetails(SalesChannel.Pickup, "Ana", null), s.Owner, database.BranchId);
        Assert.Equal("Mitre 100", (await takeaway.FindCustomerAsync("1155554444", s.Owner))?.Address);
        var views = await TakeawayAsync(s);
        Assert.Equal((3, 100m), (views.Count, views[1].Due));
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Accounts.DispatchAsync(views[1].Account.Id, "Juan", s.Owner, database.BranchId));
    }

    [Fact]
    public async Task ADeliveryWithoutWhatTheCourierNeeds_IsRejected()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        DeliveryDetails[] wrong =
        [
            ToAna with { CustomerName = " " }, ToAna with { Phone = null }, ToAna with { Phone = "123" }, ToAna with { Address = "" },
            ToAna with { Zone = null }, ToAna with { Zone = "Lejos" }, ToAna with { PaysWith = 200m }, ToAna with { Channel = SalesChannel.Salon },
            ToAna with { PromisedAt = BusinessClock.Now.AddHours(-1) }
        ];
        foreach (var details in wrong)
            await Assert.ThrowsAsync<OrderRejectedException>(() => takeaway.SubmitAsync(s.Round(), details, s.Owner, database.BranchId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => takeaway.SubmitAsync(s.Round(), ToAna, s.Waiter, database.BranchId));

        Assert.Empty(await TakeawayAsync(s));
        Assert.Equal(Stock, s.Ingredient.CurrentStock);
    }

    [Fact]
    public async Task TipsOfADelivery_BelongToTheCourier()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await TakeawayOf(s).SubmitAsync(s.Round(), ToAna, s.Owner, database.BranchId);
        var view = Assert.Single(await TakeawayAsync(s));
        await s.Accounts.DispatchAsync(view.Account.Id, "Juan", s.Owner, database.BranchId);
        await s.Accounts.ChargeAsync(AccountService.PrepareCharge(view), Pay(PaymentMethod.Transfer, 250m, tip: 20m), s.Owner, null, database.BranchId);
        Assert.Equal(new WaiterTips("Juan", 20m), Assert.Single((await s.SalonAsync()).Tips));
    }

    [PostgresFact]
    public async Task OnPostgres_TheSameDeliverySentAtOnce_IsStoredOnce()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        var request = s.Round();
        var orders = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => takeaway.SubmitAsync(request, ToAna, s.Owner, database.BranchId))));
        Assert.Single(orders.Select(o => o.Id).Distinct());
        Assert.Single(await TakeawayAsync(s));
    }

    [Fact]
    public void Zones_AreReadFromText()
    {
        var zones = DeliveryZone.Clean(DeliveryZone.Parse("Centro: 1500\n Barrio Norte : $ 2500,50 \n"));
        Assert.Equal([("Centro", 1500m), ("Barrio Norte", 2500.50m)], zones.Select(z => (z.Name, z.Fee)));
        Assert.Equal("Centro: 1500\nBarrio Norte: 2500,5", DeliveryZone.Format(zones));
        foreach (var wrong in new[] { "Centro", "Centro: 1.500", "Centro: 1\ncentro: 2", ": 5" })
            Assert.Throws<InvalidOperationException>(() => DeliveryZone.Clean(DeliveryZone.Parse(wrong)));
    }
}
