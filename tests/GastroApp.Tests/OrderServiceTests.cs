using GastroApp.Models;
using GastroApp.Services;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Tests;

/// <summary>Orders of the waiters: stored once, priced by the server, and never lost because the catalog changed.</summary>
public class OrderServiceTests
{
    private sealed class FixedStorage(DataStorageService storage) : ITenantStorageAccessor
    {
        public DataStorageService GetCurrent() => storage;
        public void RequireModuleAccess(AppModule? requiredModule = null) { }
    }

    private sealed record Setup(WorkspaceTestDatabase Database, DataStorageService Storage, OrderService Orders, User Waiter, User Other, Product Product)
    {
        public OrderRequest NewOrder(params OrderOptionRequest[] options) =>
            new(Guid.NewGuid(), " Mesa 4 ", null, Waiter.Id, Database.BranchId, 90, false, [new OrderLineRequest(Product.Id, 2, "sin sal", options)]);

        public Task<Order> Send(OrderRequest order, User? actor = null) => Orders.SubmitAsync(order, actor ?? Waiter, Database.BranchId);

        public Task Prepare(Order order, string area, PreparationStatus status, User actor) =>
            Orders.SetPreparationAsync(order.Id, area, status, actor, Database.BranchId);

        public async Task<OrderStatus> StatusAsync() => (await Orders.GetRecentAsync(Waiter, Database.BranchId))[0].Status;

        public User AddUser(string name, UserRole role)
        {
            var user = new User { Id = Storage.GetNextUserId(), BusinessId = Database.BusinessId, Username = name, PasswordHash = "hash", Role = role, IsActive = true };
            Storage.Users.Add(user);
            return user;
        }

        public Product AddProduct(string name, ProductCategory category)
        {
            category.Id = Storage.GetNextProductCategoryId();
            Storage.ProductCategories.Add(category);
            var product = new Product { Id = Storage.GetNextProductId(), Name = name, Price = 10m, CategoryId = category.Id };
            Storage.Products.Add(product);
            return product;
        }

        public async Task<int> CountAsync()
        {
            await using var db = Database.CreateDbContext();
            return await db.Orders.CountAsync();
        }
    }

    private static async Task<Setup> PrepareAsync(WorkspaceTestDatabase database)
    {
        var storage = await database.InitializeAsync();
        User Add(string name, UserRole role)
        {
            var user = new User { Id = storage.GetNextUserId(), BusinessId = database.BusinessId, Username = name, PasswordHash = "hash", Role = role, IsActive = true };
            storage.Users.Add(user);
            return user;
        }
        var product = new Product
        {
            Id = storage.GetNextProductId(), Name = "Café", Price = 100m, IsActive = true,
            OptionGroups = [new ProductOptionGroup { Name = "Tamaño", IsRequired = true, Options = [new() { Name = "Chico" }, new() { Name = "Grande", PriceDelta = 50m }] }]
        };
        storage.Products.Add(product);
        var accessor = new FixedStorage(storage);
        var store = new PostgresOrderStore(database);
        var sales = new SaleService(accessor, new RecipeService(accessor), new IngredientService(accessor));
        var orders = new OrderService(accessor, store, new AccountService(accessor, store, sales), sales);
        return new Setup(database, storage, orders, Add("mozo1", UserRole.Waiter), Add("mozo2", UserRole.Waiter), product);
    }

    private static readonly OrderOptionRequest Large = new("Tamaño", "Grande");

    [Fact]
    public async Task Resending_ReturnsTheStoredOrder_EvenIfTheCatalogChanged()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var request = s.NewOrder(Large);

        var first = await s.Send(request);
        s.Product.IsActive = false;
        var again = await s.Send(request with { AgeSeconds = 500, KitchenAlreadyTold = true }, s.Other);

        Assert.Equal(first.Id, again.Id);
        Assert.Equal(1, await s.CountAsync());
        Assert.Equal(("Mesa 4", 300m, "mozo1"), (again.Reference, again.Total, again.TakenByUsername));
        Assert.Equal((150m, 2, "sin sal"), (again.Lines[0].UnitPrice, again.Lines[0].Quantity, again.Lines[0].Notes));
        Assert.Equal(90, (again.ReceivedAtUtc - again.TakenAtUtc).TotalSeconds, 1d);
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Send(request with { Reference = "Mesa 5" }));
    }

    [PostgresFact]
    public async Task SimultaneousDeliveries_StoreASingleOrder()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var s = await PrepareAsync(database);
        var request = s.NewOrder(Large);

        var stored = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => s.Send(request))));

        Assert.Single(stored.Select(o => o.Id).Distinct());
        Assert.Equal(1, await s.CountAsync());
    }

    [PostgresFact]
    public async Task SimultaneousOrders_GetConsecutiveNumbers()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var s = await PrepareAsync(database);

        var stored = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => s.Send(s.NewOrder(Large)))));

        Assert.Equal(Enumerable.Range(1, 12), stored.Select(o => o.Number).Order());
    }

    [Fact]
    public async Task EachAreaPreparesItsPart_AndTheOrderIsReadyWhenAllFinish()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var cook = s.AddUser("cocina", UserRole.Kitchen);
        s.Storage.BusinessSettings.Operational.PreparationAreas = ["Cocina", "Barra"];
        var bar = s.AddProduct("Trago", new ProductCategory { Name = "Tragos", PreparationArea = "Barra" });
        var water = s.AddProduct("Agua", new ProductCategory { Name = "Bebidas", SkipsPreparation = true });
        var request = s.NewOrder(Large);
        var order = await s.Send(request with { Lines = [.. request.Lines!, new(bar.Id, 1, null, null), new(water.Id, 1, null, null)] });

        Assert.Equal(["Cocina", "Barra", null], order.Lines.Select(l => l.PreparationArea));
        Assert.Equal((1, OrderStatus.Received), (order.Number, order.Status));
        await s.Prepare(order, "Cocina", PreparationStatus.Ready, cook);
        Assert.Equal(OrderStatus.InPreparation, await s.StatusAsync());
        await s.Prepare(order, "Barra", PreparationStatus.Ready, cook);
        Assert.Equal(OrderStatus.Ready, await s.StatusAsync());
        await s.Prepare(order, "Barra", PreparationStatus.InPreparation, cook);
        Assert.Equal(OrderStatus.InPreparation, await s.StatusAsync());

        await s.Orders.DeliverAsync(order.Id, s.Waiter, database.BranchId);
        Assert.Empty((await s.Orders.GetKitchenAsync(cook, database.BranchId)).Orders);
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Prepare(order, "Barra", PreparationStatus.Ready, cook));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => s.Prepare(order, "Barra", PreparationStatus.Ready, s.Waiter));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => s.Orders.DeliverAsync(order.Id, cook, database.BranchId));
    }

    [Fact]
    public async Task Cancelling_StaysOnTheKitchenScreenUntilItIsSeen_AndNeedsAManagerOnceStarted()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var cook = s.AddUser("cocina", UserRole.Kitchen);
        var manager = s.AddUser("encargado", UserRole.Manager);
        async Task<int> OnScreen() => (await s.Orders.GetKitchenAsync(cook, database.BranchId)).Orders.Count;

        var untouched = await s.Send(s.NewOrder(Large));
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Orders.CancelAsync(untouched.Id, s.Other, database.BranchId));
        Assert.Equal(OrderStatus.Cancelled, (await s.Orders.CancelAsync(untouched.Id, s.Waiter, database.BranchId)).Status);
        Assert.Equal(1, await OnScreen());
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Prepare(untouched, "Cocina", PreparationStatus.Ready, cook));
        await s.Prepare(untouched, "Cocina", PreparationStatus.CancellationSeen, cook);
        Assert.Equal(0, await OnScreen());

        var started = await s.Send(s.NewOrder(Large));
        await s.Prepare(started, "Cocina", PreparationStatus.InPreparation, cook);
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Orders.CancelAsync(started.Id, s.Waiter, database.BranchId));
        await s.Prepare(started, "Cocina", PreparationStatus.Ready, cook);
        await s.Orders.CancelAsync(started.Id, manager, database.BranchId);
        Assert.Equal(1, await OnScreen());
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Orders.DeliverAsync(started.Id, s.Waiter, database.BranchId));
    }

    [Fact]
    public async Task AnOrderTheKitchenAlreadyKnows_IsNotShownAgain()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.NewOrder(Large) with { KitchenAlreadyTold = true });

        Assert.Empty((await s.Orders.GetKitchenAsync(s.AddUser("cocina", UserRole.Kitchen), database.BranchId)).Orders);
    }

    [Fact]
    public async Task AnUnavailableProduct_IsRejected_UnlessItWasAlreadyServed()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var unknownSize = s.NewOrder(new OrderOptionRequest("Tamaño", "Mediano"));

        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Send(s.NewOrder()));
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Send(unknownSize));
        s.Product.IsActive = false;
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Send(s.NewOrder(Large)));
        Assert.Equal(0, await s.CountAsync());

        Assert.Contains("no estaba disponible", (await s.Send(s.NewOrder(Large) with { KitchenAlreadyTold = true })).ReviewReason);
        var served = await s.Send(unknownSize with { KitchenAlreadyTold = true });
        Assert.Contains("revisá el precio", served.ReviewReason);
        Assert.Equal("Tamaño: Mediano", served.Lines[0].OptionsSummary);
    }

    [Fact]
    public async Task InvalidOrders_AndOtherRoles_AreRefused()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var valid = s.NewOrder(Large);
        var employee = new User { Id = s.Storage.GetNextUserId(), BusinessId = database.BusinessId, Username = "caja", PasswordHash = "hash", Role = UserRole.Employee, IsActive = true };
        s.Storage.Users.Add(employee);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => s.Send(valid, employee));
        foreach (var invalid in new[]
        {
            valid with { ClientOrderId = Guid.Empty },
            valid with { Reference = " " },
            valid with { Reference = new string('x', Order.MaxReferenceLength + 1) },
            valid with { Notes = new string('x', Order.MaxNotesLength + 1) },
            valid with { Lines = [] },
            valid with { Lines = [valid.Lines![0] with { Quantity = 0 }] },
            valid with { Lines = [valid.Lines![0] with { ProductId = 9999 }] }
        })
            await Assert.ThrowsAsync<OrderRejectedException>(() => s.Send(invalid));
        Assert.Equal(0, await s.CountAsync());
    }

    [Fact]
    public async Task Delivery_KeepsTheBranch_AndOnlyAcceptsAnAuthorWhoTakesOrders()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var employee = new User { Id = s.Storage.GetNextUserId(), BusinessId = database.BusinessId, Username = "caja", PasswordHash = "hash", Role = UserRole.Employee, IsActive = true };
        s.Storage.Users.Add(employee);

        var fromAnotherBranch = await s.Orders.SubmitAsync(s.NewOrder(Large), s.Other, database.BranchId + 1);
        Assert.Equal((database.BranchId, "mozo1"), (fromAnotherBranch.BranchId, fromAnotherBranch.TakenByUsername));
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Send(s.NewOrder(Large) with { BranchId = 9999 }));
        Assert.Equal("mozo2", (await s.Send(s.NewOrder(Large) with { TakenByUserId = employee.Id }, s.Other)).TakenByUsername);
    }

    [Fact]
    public async Task Recent_ShowsWhatTheWaiterTookOrDelivered()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var delivered = await s.Send(s.NewOrder(Large), s.Other);
        await s.Send(s.NewOrder(Large));

        Assert.Equal(2, (await s.Orders.GetRecentAsync(s.Waiter, database.BranchId)).Count);
        Assert.Equal(delivered.Id, Assert.Single(await s.Orders.GetRecentAsync(s.Other, database.BranchId)).Id);
        Assert.Empty(await s.Orders.GetRecentAsync(s.Waiter, database.BranchId + 1));
    }

    [Fact]
    public async Task AnAreaInUse_CannotBeRemoved()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var owner = s.AddUser("dueño", UserRole.Owner);
        var settings = new BusinessSettingsService(new FixedStorage(s.Storage), new RecipeService(new FixedStorage(s.Storage)));
        var categories = new ProductCategoryService(s.Storage);
        void SetAreas(params string[] areas)
        {
            var changed = settings.OperationalSettings;
            changed.PreparationAreas = [.. areas];
            settings.UpdateOperationalSettings(changed, owner);
        }

        SetAreas("Cocina", " barra ");
        categories.Add(new ProductCategory { Name = "Tragos", PreparationArea = "BARRA" });
        var drinks = categories.GetAll().Single(c => c.Name == "Tragos");
        Assert.Equal("barra", drinks.PreparationArea);
        Assert.Throws<InvalidOperationException>(() => SetAreas("Cocina"));
        Assert.Throws<InvalidOperationException>(() => categories.Update(new ProductCategory { Id = drinks.Id, Name = "Tragos", PreparationArea = "Parrilla" }));

        drinks.PreparationArea = null;
        categories.Update(drinks);
        SetAreas("Parrilla");
        Assert.Equal("Parrilla", settings.OperationalSettings.AreaFor(drinks));
    }

    [Fact]
    public async Task ACounterSale_GoesToTheKitchenOnce_AndIsCancelledWithTheSale()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var cashier = s.AddUser("caja", UserRole.Cashier);
        var cook = s.AddUser("cocina", UserRole.Kitchen);
        var water = s.AddProduct("Agua", new ProductCategory { Name = "Bebidas", SkipsPreparation = true });
        Sale AddSale(int id, Product product)
        {
            var sale = new Sale { Id = id, ClientOperationId = Guid.NewGuid(), Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = 100m, Quantity = 2 }] };
            s.Storage.Sales.Add(sale);
            return sale;
        }
        Task<Order?> SendSale(Sale sale) => s.Orders.SendSaleAsync(sale.Id, cashier, database.BranchId);
        var food = AddSale(1, s.Product);

        s.Storage.BusinessSettings.Operational.SendSalesToKitchen = false;
        Assert.Null(await SendSale(food));
        s.Storage.BusinessSettings.Operational.SendSalesToKitchen = true;
        Assert.Null(await SendSale(AddSale(2, water)));
        var order = await SendSale(food);
        Assert.Equal(order!.Id, (await SendSale(food))!.Id);
        Assert.Equal((SalesChannel.Counter, 1, 200m), (order.Channel, order.Number, order.Total));

        Assert.Single(await s.Orders.GetActiveAsync(cashier, database.BranchId));
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Orders.CancelAsync(order.Id, s.AddUser("encargado", UserRole.Manager), database.BranchId));
        var fromWaiter = await s.Send(s.NewOrder(Large));
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Orders.DeliverAsync(fromWaiter.Id, cashier, database.BranchId));

        food.Status = SaleStatus.Cancelled;
        Assert.Single(await s.Orders.GetActiveAsync(cashier, database.BranchId));
        Assert.Contains((await s.Orders.GetKitchenAsync(cook, database.BranchId)).Orders, o => o.Id == order.Id && o.Status == OrderStatus.Cancelled);
    }
}
