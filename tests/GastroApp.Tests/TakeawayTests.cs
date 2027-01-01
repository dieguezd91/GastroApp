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
        return new TakeawayService(new FixedStorage(s.Storage), s.Orders, s.Accounts, new PostgresCustomerStore(s.Database));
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
    public async Task AProduct_HasItsOwnPriceToTakeAway_AndIsOnlySoldWhereItBelongs()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        var products = new ProductService(s.Storage);
        void Edit(ProductPlace place, decimal? price)
        {
            var copy = products.GetById(s.Product.Id)!.Copy();
            (copy.SoldIn, copy.TakeawayPrice) = (place, price);
            products.Update(copy);
        }

        Edit(ProductPlace.Everywhere, 130m);
        var stored = database.Reload().Products.Single(p => p.Id == s.Product.Id);
        Assert.Equal((100m, 130m, ProductPlace.Everywhere), (stored.Price, stored.TakeawayPrice, stored.SoldIn));
        // Two units and the delivery; the table pays the price of the store.
        Assert.Equal(310m, (await takeaway.SubmitAsync(s.Round(), ToAna, s.Owner, database.BranchId)).Total);
        Assert.Equal(200m, (await s.Send(s.Round())).Total);

        // A percentage changes both prices.
        products.ApplyBulkPriceUpdate(new BulkPriceUpdateRequest(10m, RoundingStep: 10m), s.Owner);
        Assert.Equal((110m, 140m), (products.GetById(s.Product.Id)!.Price, products.GetById(s.Product.Id)!.TakeawayPrice));

        Edit(ProductPlace.OnlyTakeaway, null);
        Assert.Contains("solo se vende para retiro y envío", (await Assert.ThrowsAsync<OrderRejectedException>(() => s.Send(s.Round()))).Message);
        Assert.DoesNotContain(s.Orders.GetMenu(s.Waiter), m => m.Product.Id == s.Product.Id);
        Assert.Contains("solo se vende para retiro y envío", Assert.Throws<InvalidOperationException>(() => s.Sales.Add(new Sale
        {
            Items = [new SaleItem { ProductId = s.Product.Id, ProductName = s.Product.Name, Price = 110m, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 110m, ReceivedAmount = 110m }]
        }, s.Owner)).Message);

        Edit(ProductPlace.OnlyInStore, 140m);
        Assert.Null(products.GetById(s.Product.Id)!.TakeawayPrice);
        Assert.Contains("solo se vende en el local", (await Assert.ThrowsAsync<OrderRejectedException>(() => takeaway.SubmitAsync(s.Round(), ToAna, s.Owner, database.BranchId))).Message);
        Assert.Throws<InvalidOperationException>(() => Edit(ProductPlace.Everywhere, 0m));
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

    // Moves the clock to the day of the order: the kitchen gets it now.
    private static async Task ReleaseAsync(Setup s, int orderId)
    {
        await using var db = s.Database.CreateDbContext();
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(row => row.SetProperty(o => o.ReleaseAtUtc, DateTime.UtcNow.AddMinutes(-1))
            .SetProperty(o => o.ReceivedAtUtc, DateTime.UtcNow.AddDays(-3)).SetProperty(o => o.PromisedAtUtc, DateTime.UtcNow.AddHours(2)));
    }

    private static DeliveryDetails InDays(int days) => ToAna with { PromisedAt = BusinessClock.Today.AddDays(days).AddHours(13) };

    [Fact]
    public async Task AnOrderForAnotherDay_ReachesTheKitchenThatDay_AndCanLeaveADeposit()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);

        var order = await takeaway.SubmitAsync(s.Round(), InDays(3), s.Owner, database.BranchId);
        var today = await takeaway.SubmitAsync(s.Round(quantity: 1), ToAna, s.Owner, database.BranchId);
        Assert.Equal((BusinessClock.Today.AddDays(3), 1, 1), (order.BusinessDay.ToDateTime(TimeOnly.MinValue), order.Number, today.Number));
        Assert.True(order.IsScheduled);
        Assert.Equal(today.Id, Assert.Single((await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders).Id);
        Assert.Equal(today.Id, Assert.Single(await s.Orders.GetActiveAsync(s.Owner, database.BranchId)).Id);
        Assert.Equal(Stock - 1m, s.Ingredient.CurrentStock);

        var view = (await TakeawayAsync(s)).Single(v => v.IsScheduled);
        await s.Accounts.PayOnAccountAsync(view.Account.Id, Guid.NewGuid(), Pay(PaymentMethod.Cash, 100m), s.Owner, database.BranchId);
        view = (await TakeawayAsync(s)).Single(v => v.IsScheduled);
        Assert.Equal((150m, Stock - 1m), (view.Due, s.Ingredient.CurrentStock));
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Accounts.DispatchAsync(view.Account.Id, "Juan", s.Owner, database.BranchId));

        await ReleaseAsync(s, order.Id);
        Assert.Equal(2, (await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders.Count);
        Assert.Equal(Stock - 3m, s.Ingredient.CurrentStock);
        await s.Accounts.DispatchAsync(view.Account.Id, "Juan", s.Owner, database.BranchId);
    }

    [Fact]
    public async Task AnOrderForAnotherDay_CancelledBefore_NeverReachesTheKitchen()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        var order = await takeaway.SubmitAsync(s.Round(), InDays(2) with { Notice = KitchenNotice.DayBefore }, s.Owner, database.BranchId);
        Assert.Equal(BusinessClock.Today.AddDays(1), order.BusinessDay.ToDateTime(TimeOnly.MinValue));

        await s.Orders.CancelAsync(order.Id, s.Owner, database.BranchId);
        Assert.Empty(await TakeawayAsync(s));
        await using (var db = database.CreateDbContext())
            await db.Orders.ExecuteUpdateAsync(row => row.SetProperty(o => o.ReleaseAtUtc, DateTime.UtcNow).SetProperty(o => o.CancelledAtUtc, DateTime.UtcNow.AddMinutes(-5)));
        Assert.Empty((await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders);
        Assert.Equal(Stock, s.Ingredient.CurrentStock);

        // To prepare it now, the kitchen is told at once and the ingredients leave.
        await takeaway.SubmitAsync(s.Round(), InDays(2) with { Notice = KitchenNotice.Now }, s.Owner, database.BranchId);
        Assert.Single((await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders);
        Assert.Equal(Stock - 2m, s.Ingredient.CurrentStock);
        foreach (var wrong in new[] { InDays(91), InDays(-1) })
            await Assert.ThrowsAsync<OrderRejectedException>(() => takeaway.SubmitAsync(s.Round(), wrong, s.Owner, database.BranchId));
    }

    [Fact]
    public async Task ASentOrder_CanBeCorrected_WithoutLoadingItAgain()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        await takeaway.SubmitAsync(s.Round(quantity: 1), ToAna, s.Owner, database.BranchId);
        var scheduled = await takeaway.SubmitAsync(s.Round(), InDays(3), s.Owner, database.BranchId);
        var ids = (await TakeawayAsync(s)).ToDictionary(v => v.IsScheduled, v => v.Account.Id);
        Task Correct(int id, string? address, DateTime? promised) => takeaway.CorrectAsync(id,
            new DeliveryCorrection("1155554444", address, null, promised, KitchenNotice.SameDay), s.Owner, database.BranchId);

        await Correct(ids[false], "Mitre 200", null);
        Assert.Equal("Mitre 200", (await TakeawayAsync(s)).Single(v => !v.IsScheduled).Account.Address);
        Assert.Equal("Mitre 200", (await takeaway.FindCustomerAsync("1155554444", s.Owner))?.Address);
        await Assert.ThrowsAsync<OrderRejectedException>(() => Correct(ids[false], " ", null));
        await Assert.ThrowsAsync<OrderRejectedException>(() => Correct(ids[false], "Mitre 200", InDays(3).PromisedAt));

        // The phone was wrong: the order belongs to the right customer, and the mistaken one disappears with its last order.
        Task Phone(int id, string phone) => takeaway.CorrectAsync(id,
            new DeliveryCorrection(phone, "Mitre 200", null, id == ids[true] ? InDays(3).PromisedAt : null, KitchenNotice.SameDay), s.Owner, database.BranchId);
        await Phone(ids[false], "1122223333");
        Assert.NotNull(await takeaway.FindCustomerAsync("1155554444", s.Owner));
        await Phone(ids[true], "1122223333");
        Assert.Null(await takeaway.FindCustomerAsync("1155554444", s.Owner));
        var right = await takeaway.FindCustomerAsync("1122223333", s.Owner);
        Assert.Equal(("Ana", "Mitre 200"), (right?.Name, right?.Address));
        Assert.All(await TakeawayAsync(s), v => Assert.Equal(right!.Id, v.Account.CustomerId));

        // Brought forward to now: it takes the next number of today and reaches the kitchen.
        await Correct(ids[true], "Mitre 100", null);
        var kitchen = (await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders;
        Assert.Equal([1, 2], kitchen.Select(o => o.Number).Order());
        Assert.NotNull(kitchen.Single(o => o.Id == scheduled.Id).ReleaseAtUtc);
        Assert.Equal(Stock - 3m, s.Ingredient.CurrentStock);
    }

    [Fact]
    public async Task ProductsAddedToASentOrder_ReachTheKitchenAlone_AndAreChargedWithIt()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        var first = await takeaway.SubmitAsync(s.Round(), ToAna, s.Owner, database.BranchId);
        var id = Assert.Single(await TakeawayAsync(s)).Account.Id;
        await s.Orders.SetPreparationAsync(first.Id, "Cocina", PreparationStatus.Ready, s.Owner, database.BranchId);
        Task<Order> Add(OrderRequest request, decimal? bill) => takeaway.AddProductsAsync(id, request, bill, s.Owner, database.BranchId);

        // 250 already, and 300 more: the bill of 500 is no longer enough, and nothing is stored.
        var request = s.Round(quantity: 3);
        await Assert.ThrowsAsync<OrderRejectedException>(() => Add(request, 500m));
        Assert.Equal(Stock - 2m, s.Ingredient.CurrentStock);
        var added = await Add(request, 600m);
        Assert.Equal(added.Id, (await Add(request, 600m)).Id);
        await Assert.ThrowsAsync<OrderRejectedException>(() => Add(request with { Notes = "otra cosa" }, 600m));

        // The delivery is paid once.
        var view = Assert.Single(await TakeawayAsync(s));
        Assert.Equal((550m, 600m, first.Id, OrderStatus.InPreparation), (view.Due, view.Account.PaysWith, view.Main?.Id, view.Preparation));
        Assert.Equal(Stock - 5m, s.Ingredient.CurrentStock);
        var kitchen = (await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders;
        var ticket = kitchen.Single(o => o.Id == added.Id);
        Assert.Equal((3, OrderStatus.Received, first.Number), (Assert.Single(ticket.Lines).Quantity, ticket.Status, ticket.AddedToNumber));
        Assert.Equal((OrderStatus.Ready, null), (kitchen.Single(o => o.Id == first.Id).Status, kitchen.Single(o => o.Id == first.Id).AddedToNumber));
        Assert.Equal(first.Number, (await s.Orders.GetActiveAsync(s.Owner, database.BranchId)).Single(o => o.Id == added.Id).AddedToNumber);

        // The fee belongs to the first one, so it cannot be cancelled leaving the rest.
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Orders.CancelAsync(first.Id, s.Owner, database.BranchId));
        await s.Accounts.DispatchAsync(id, "Juan", s.Owner, database.BranchId);
        Assert.Contains("Juan", (await Assert.ThrowsAsync<OrderRejectedException>(() => Add(s.Round(), 1000m))).Message);
        Assert.Equal(550m, (await s.Charge(AccountService.PrepareCharge(view))).Total);
        await s.Accounts.CompleteAsync(id, s.Owner, database.BranchId);
        Assert.Empty(await s.Orders.GetActiveAsync(s.Owner, database.BranchId));
        await Assert.ThrowsAsync<OrderRejectedException>(() => Add(s.Round(), 1000m));
        var customer = await takeaway.FindCustomerAsync("1155554444", s.Owner);
        Assert.Equal(1, (await new CustomerService(new FixedStorage(s.Storage), new PostgresCustomerStore(database)).GetHistoryAsync(customer!.Id, s.Owner)).Count);
    }

    [Fact]
    public async Task ProductsAddedAfterPaying_AreOwed_AndATableAcceptsNone()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        await takeaway.SubmitAsync(s.Round(), new DeliveryDetails(SalesChannel.Pickup, "Ana", null), s.Owner, database.BranchId);
        var view = Assert.Single(await TakeawayAsync(s));
        await s.Charge(AccountService.PrepareCharge(view));
        await takeaway.AddProductsAsync(view.Account.Id, s.Round(quantity: 1), null, s.Owner, database.BranchId);

        view = Assert.Single(await TakeawayAsync(s));
        Assert.Equal((300m, 100m, false), (view.Total, view.Due, view.IsSettled));
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Orders.CancelTakeawayAsync(view.Account.Id, s.Owner, database.BranchId));
        Assert.Equal(100m, (await s.Charge(AccountService.PrepareCharge(view))).Total);

        await s.Send(s.Round());
        var table = await s.AccountAsync();
        await Assert.ThrowsAsync<OrderRejectedException>(() => takeaway.AddProductsAsync(table.Account.Id, s.Round(), null, s.Owner, database.BranchId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => takeaway.AddProductsAsync(view.Account.Id, s.Round(), null, s.Waiter, database.BranchId));
        await Assert.ThrowsAsync<OrderRejectedException>(() => takeaway.AddProductsAsync(view.Account.Id, s.Round(quantity: 99), null, s.Owner, database.BranchId));
    }

    [Fact]
    public async Task TheDiscountOfAnOrder_AppliesToWhatIsAdded()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        await takeaway.SubmitAsync(s.Round(), ToAna, s.Owner, database.BranchId);
        var id = Assert.Single(await TakeawayAsync(s)).Account.Id;
        await s.Accounts.SetDiscountAsync(id, DiscountType.Percentage, 10m, s.Owner, null, database.BranchId);

        // 250 and 100 more, less 10%: 315.
        await Assert.ThrowsAsync<OrderRejectedException>(() => takeaway.AddProductsAsync(id, s.Round(quantity: 1), 314m, s.Owner, database.BranchId));
        await takeaway.AddProductsAsync(id, s.Round(quantity: 1), 315m, s.Owner, database.BranchId);
        Assert.Equal(315m, Assert.Single(await TakeawayAsync(s)).Due);
    }

    [Fact]
    public async Task CancellingAnOrderWithAddedProducts_CancelsAllOrNothing()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        var cashier = new User { Id = s.Storage.GetNextUserId(), BusinessId = database.BusinessId, Username = "caja", PasswordHash = "hash", Role = UserRole.Employee, IsActive = true };
        s.Storage.Users.Add(cashier);
        s.Storage.SaveToFile();
        await takeaway.SubmitAsync(s.Round(), ToAna, s.Owner, database.BranchId);
        var id = Assert.Single(await TakeawayAsync(s)).Account.Id;
        var added = await takeaway.AddProductsAsync(id, s.Round(quantity: 1), null, s.Owner, database.BranchId);
        await s.Orders.SetPreparationAsync(added.Id, "Cocina", PreparationStatus.InPreparation, s.Owner, database.BranchId);

        // The kitchen started what was added: who cannot cancel sales cancels nothing.
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Orders.CancelTakeawayAsync(id, cashier, database.BranchId));
        Assert.Equal(2, Assert.Single(await TakeawayAsync(s)).ActiveOrders.Count());

        await s.Orders.CancelTakeawayAsync(id, s.Owner, database.BranchId);
        Assert.Empty(await TakeawayAsync(s));
        Assert.All((await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders, o => Assert.NotNull(o.CancelledAtUtc));
    }

    [Fact]
    public async Task ProductsAddedToAnOrderForAnotherDay_ArriveAndMoveWithIt()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        var order = await takeaway.SubmitAsync(s.Round(), InDays(3), s.Owner, database.BranchId);
        var id = Assert.Single(await TakeawayAsync(s)).Account.Id;
        var added = await takeaway.AddProductsAsync(id, s.Round(quantity: 1), 1000m, s.Owner, database.BranchId);
        Assert.Equal((order.BusinessDay, order.ReleaseAtUtc, order.PromisedAtUtc, 2), (added.BusinessDay, added.ReleaseAtUtc, added.PromisedAtUtc, added.Number));
        Assert.Empty((await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders);
        Assert.Equal(Stock, s.Ingredient.CurrentStock);

        await takeaway.CorrectAsync(id, new DeliveryCorrection("1155554444", "Mitre 100", null, null, KitchenNotice.SameDay), s.Owner, database.BranchId);
        var kitchen = (await s.Orders.GetKitchenAsync(s.Owner, database.BranchId)).Orders;
        Assert.Equal([(order.Id, 1), (added.Id, 2)], kitchen.OrderBy(o => o.Id).Select(o => (o.Id, o.Number)));
        Assert.Equal(Stock - 3m, s.Ingredient.CurrentStock);
    }

    [Fact]
    public async Task ACustomer_IsFoundWithTheirOrders()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var takeaway = TakeawayOf(s);
        var service = new CustomerService(new FixedStorage(s.Storage), new PostgresCustomerStore(database));
        await takeaway.SubmitAsync(s.Round(quantity: 1), ToAna, s.Owner, database.BranchId);
        var cancelled = await takeaway.SubmitAsync(s.Round(), ToAna, s.Owner, database.BranchId);
        await s.Orders.CancelAsync(cancelled.Id, s.Owner, database.BranchId);
        await takeaway.SubmitAsync(s.Round(quantity: 1), new DeliveryDetails(SalesChannel.Pickup, "Beto", "1144443333"), s.Owner, database.BranchId);

        Assert.Equal(["Beto", "Ana"], (await service.SearchAsync(null, s.Owner)).Select(c => c.Name));
        foreach (var text in new[] { "aNA", "mitre 1", "5555-44", "011 5555 4444", "+54 9 11 5555 4444" })
            Assert.Equal("Ana", Assert.Single(await service.SearchAsync(text, s.Owner)).Name);
        Assert.Empty(await service.SearchAsync("nadie", s.Owner));

        var ana = Assert.Single(await service.SearchAsync("ana", s.Owner));
        var history = await service.GetHistoryAsync(ana.Id, s.Owner);
        Assert.Equal((cancelled.Id, 2, 1), (history.Orders[0].Id, history.Orders.Count, history.Count));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SearchAsync(null, s.Waiter));
    }

    [Fact]
    public void AWrittenTime_IsTheNextOne()
    {
        var night = new DateTime(2026, 12, 29, 23, 30, 0);
        var today = new PromisedTime(DateOnly.FromDateTime(night));
        Assert.Null(today.Resolve(night));
        Assert.Equal(night.AddHours(1), (today with { Time = new TimeOnly(0, 30) }).Resolve(night));
        Assert.Equal(night.Date.AddHours(20), (today with { Time = new TimeOnly(20, 0) }).Resolve(night.Date.AddHours(21)));
        var tomorrow = today with { Day = today.Day.AddDays(1) };
        Assert.Throws<OrderRejectedException>(() => tomorrow.Resolve(night));
        Assert.Equal(night.Date.AddDays(1).AddHours(10), (tomorrow with { Time = new TimeOnly(10, 0) }).Resolve(night));
    }

    [Fact]
    public void Zones_AreReadFromText()
    {
        var zones = DeliveryZone.Clean(DeliveryZone.Parse("Centro: 1500\n Barrio Norte : $ 2500,50 \n"));
        Assert.Equal([("Centro", 1500m), ("Barrio Norte", 2500.50m)], zones.Select(z => (z.Name, z.Fee)));
        Assert.Equal(1500m, DeliveryZone.Parse("Centro: 1.500").Single().Fee);
        Assert.Equal("Centro: 1500\nBarrio Norte: 2500,5", DeliveryZone.Format(zones));
        foreach (var wrong in new[] { "Centro", "Centro: 1.50.0", "Centro: 1\ncentro: 2", ": 5" })
            Assert.Throws<InvalidOperationException>(() => DeliveryZone.Clean(DeliveryZone.Parse(wrong)));
    }
}
