using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;

namespace GastroApp.Tests;

public class ServerSavedPosCartTests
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

    private static async Task<(SqliteConnection Connection, IDbContextFactory<GastroDbContext> Factory)> CreateMigratedFactoryAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new SqliteDbContextFactory(connection);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        return (connection, factory);
    }

    private static Sale BuildSampleSale(string firstName, int firstQty, string? notes = null) => new()
    {
        DiscountType = DiscountType.Percentage,
        DiscountValue = 10m,
        Items =
        [
            new SaleItem
            {
                ProductId = 1,
                ProductName = firstName,
                Price = 200m,
                Quantity = firstQty,
                Notes = notes,
                DiscountType = DiscountType.Fixed,
                DiscountValue = 20m
            },
            new SaleItem
            {
                ProductId = 2,
                ProductName = "Medialuna",
                Price = 100m,
                Quantity = 3
            }
        ]
    };

    [Fact]
    public async Task PosCartDraftMigration_EnforcesSingleActivePerOperator_AndUniqueClientOperationId()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;
        await using var db = await factory.CreateDbContextAsync();

        var b1 = new Business { Slug = "uno", Name = "Uno" };
        db.Businesses.Add(b1);
        await db.SaveChangesAsync();

        var br1 = new Branch { BusinessId = b1.Id, Code = "main", Name = "Main", IsMain = true };
        db.Branches.Add(br1);
        await db.SaveChangesAsync();

        var op1 = Guid.NewGuid();
        var active1 = new PosCartDraft
        {
            BusinessId = b1.Id,
            BranchId = br1.Id,
            OwnerUserId = 10,
            OwnerUsername = "cajero1",
            Status = PosCartStatus.Active,
            ClientOperationId = op1
        };
        Assert.IsAssignableFrom<IBranchScoped>(active1);
        db.PosCartDrafts.Add(active1);
        await db.SaveChangesAsync();

        // Multiple Suspended drafts for same operator are allowed.
        db.PosCartDrafts.AddRange(
            new PosCartDraft
            {
                BusinessId = b1.Id,
                BranchId = br1.Id,
                OwnerUserId = 10,
                OwnerUsername = "cajero1",
                Status = PosCartStatus.Suspended,
                Label = "Cliente 1",
                ClientOperationId = Guid.NewGuid()
            },
            new PosCartDraft
            {
                BusinessId = b1.Id,
                BranchId = br1.Id,
                OwnerUserId = 10,
                OwnerUsername = "cajero1",
                Status = PosCartStatus.Suspended,
                Label = "Cliente 2",
                ClientOperationId = Guid.NewGuid()
            });
        await db.SaveChangesAsync();

        // Second Active draft for same operator & branch fails IX_PosCartDrafts_ActivePerOperator.
        db.PosCartDrafts.Add(new PosCartDraft
        {
            BusinessId = b1.Id,
            BranchId = br1.Id,
            OwnerUserId = 10,
            OwnerUsername = "cajero1",
            Status = PosCartStatus.Active,
            ClientOperationId = Guid.NewGuid()
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // Duplicate ClientOperationId within same business fails IX_PosCartDrafts_BusinessId_ClientOperationId.
        db.PosCartDrafts.Add(new PosCartDraft
        {
            BusinessId = b1.Id,
            BranchId = br1.Id,
            OwnerUserId = 20,
            OwnerUsername = "cajero2",
            Status = PosCartStatus.Active,
            ClientOperationId = op1
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task PostgresAndInMemoryPosCartStores_PersistReconnectSuspendResumeIsolate_AndClearOnReset()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var users = new TenantUserService(factory);

        var biz1 = await tenants.CreateBusinessAsync("local-1", "Local 1");
        var br1 = (await tenants.GetBranchesAsync(biz1.Id)).Single();
        var owner1 = await users.EnsureDefaultOwnerAsync(biz1.Id);
        var cashier1 = await users.CreateUserAsync(biz1.Id, "cajero1", "Clave123!", UserRole.Cashier, defaultBranchId: br1.Id);
        var cashier2 = await users.CreateUserAsync(biz1.Id, "cajero2", "Clave123!", UserRole.Cashier, defaultBranchId: br1.Id);
        var kitchen = await users.CreateUserAsync(biz1.Id, "cocina1", "Clave123!", UserRole.Kitchen, defaultBranchId: br1.Id);

        var biz2 = await tenants.CreateBusinessAsync("local-2", "Local 2");
        var br2 = (await tenants.GetBranchesAsync(biz2.Id)).Single();
        var otherOwner = await users.EnsureDefaultOwnerAsync(biz2.Id);

        await VerifyStoreContractAsync(
            factory,
            new PostgresPosCartStore(factory),
            () => new PostgresPosCartStore(factory),
            biz1.Id, br1.Id, br2.Id, cashier1, cashier2, kitchen, otherOwner,
            keptAdminAfterReset: owner1,
            onReset: async () =>
            {
                var bridge = new PostgresWorkspaceBridge(factory);
                var storage = DataStorageService.CreatePostgresBacked();
                await bridge.InitializeWorkspaceAsync(storage, biz1.Id, br1.Id);
                storage.ResetAll(owner1);
            });

        // Also test InMemoryPosCartStore + DataStorageService.OnWorkspaceReset contract.
        var tempJson = Path.Combine(Path.GetTempPath(), $"gastro-cart-reset-{Guid.NewGuid():N}.json");
        var jsonStorage = new DataStorageService(tempJson);
        var inMemory = new InMemoryPosCartStore(jsonStorage);
        var jsonAdmin = jsonStorage.Users.First();
        jsonAdmin.BusinessId = biz1.Id;
        await VerifyStoreContractAsync(
            factory,
            inMemory,
            () => inMemory,
            biz1.Id, br1.Id, br2.Id, cashier1, cashier2, kitchen, otherOwner,
            keptAdminAfterReset: jsonAdmin,
            onReset: () =>
            {
                jsonStorage.ResetAll(jsonAdmin);
                return Task.CompletedTask;
            },
            verifyLiveDbDeactivation: false);
    }

    private static async Task VerifyStoreContractAsync(
        IDbContextFactory<GastroDbContext> factory,
        IPosCartStore store,
        Func<IPosCartStore> createSecondInstance,
        int biz1Id,
        int br1Id,
        int br2Id,
        User cashier1,
        User cashier2,
        User kitchen,
        User otherBizUser,
        User keptAdminAfterReset,
        Func<Task> onReset,
        bool verifyLiveDbDeactivation = true)
    {
        var op1 = Guid.NewGuid();
        var cart1 = BuildSampleSale("Café Doble", 2, "Sin azúcar");
        store.SaveActiveCart(cashier1, cart1, op1, br1Id);

        var op2 = Guid.NewGuid();
        var cart2 = new Sale { Items = [new SaleItem { ProductId = 9, ProductName = "Té", Price = 90m, Quantity = 1 }] };
        store.SaveActiveCart(cashier2, cart2, op2, br1Id);

        // The same operator charging at another point has another cart, and clearing it leaves the first one.
        store.SaveActiveCart(cashier1, cart2, Guid.NewGuid(), br1Id, "Barra");
        Assert.Equal("Té", Assert.Single(store.GetActiveCart(cashier1, br1Id, "Barra")!.Cart.Items).ProductName);
        store.ClearActiveCart(cashier1, br1Id, "Barra");

        // Fresh store instance (simulating reconnect / server restart for DB store) restores Cashier 1's active cart intact.
        var reconnected = createSecondInstance();
        var restored1 = reconnected.GetActiveCart(cashier1, br1Id);
        Assert.NotNull(restored1);
        Assert.Equal(op1, restored1!.ClientOperationId);
        Assert.Equal(DiscountType.Percentage, restored1.Cart.DiscountType);
        Assert.Equal(10m, restored1.Cart.DiscountValue);
        Assert.Equal(2, restored1.Cart.Items.Count);
        Assert.Equal("Café Doble", restored1.Cart.Items[0].ProductName);
        Assert.Equal("Sin azúcar", restored1.Cart.Items[0].Notes);
        Assert.Equal("Medialuna", restored1.Cart.Items[1].ProductName);

        // Operator & tenant isolation.
        var restored2 = reconnected.GetActiveCart(cashier2, br1Id);
        Assert.NotNull(restored2);
        Assert.Equal(op2, restored2!.ClientOperationId);
        Assert.Null(reconnected.GetActiveCart(otherBizUser, br2Id));

        // Suspend Cashier 1's active cart with trimmed label.
        var suspendedSummary = reconnected.SuspendActiveCart(cashier1, restored1.Cart, restored1.ClientOperationId, "  Mesa barra  ", br1Id);
        Assert.Equal("Mesa barra", suspendedSummary.Label);
        Assert.Null(reconnected.GetActiveCart(cashier1, br1Id));
        Assert.Empty(reconnected.GetSuspendedCarts(otherBizUser, br2Id));
        var list = reconnected.GetSuspendedCarts(cashier1, br1Id);
        Assert.Single(list);

        // Build another active cart for Cashier 1, then resume suspended cart -> parks non-empty active cart first!
        var activeOp = Guid.NewGuid();
        var activeCart = new Sale { Items = [new SaleItem { ProductId = 5, ProductName = "Agua", Price = 80m, Quantity = 1 }] };
        reconnected.SaveActiveCart(cashier1, activeCart, activeOp, br1Id);

        var resumed = reconnected.ResumeSuspendedCart(cashier1, suspendedSummary.Id, br1Id);
        Assert.Equal(op1, resumed.ClientOperationId);
        Assert.Equal(2, resumed.Cart.Items.Count);

        var afterPark = reconnected.GetSuspendedCarts(cashier1, br1Id);
        var parked = Assert.Single(afterPark);
        Assert.NotEqual(suspendedSummary.Id, parked.Id);

        // Discard parked suspended cart.
        reconnected.DiscardSuspendedCart(cashier1, parked.Id, br1Id);
        Assert.Empty(reconnected.GetSuspendedCarts(cashier1, br1Id));

        // Saving an empty cart clears the active draft.
        reconnected.SaveActiveCart(cashier1, new Sale(), Guid.NewGuid(), br1Id);
        Assert.Null(reconnected.GetActiveCart(cashier1, br1Id));

        // Unauthorized role (Kitchen lacks Permission.SellPos) is blocked.
        Assert.Throws<UnauthorizedAccessException>(() => reconnected.SaveActiveCart(kitchen, cart1, Guid.NewGuid(), br1Id));

        if (verifyLiveDbDeactivation)
        {
            // Keep one suspended draft for reset verification below.
            reconnected.SuspendActiveCart(cashier2, cart2, op2, "Para reset", br1Id);

            // Live DB deactivation check in PostgresPosCartStore.
            await using var verifyDb = await factory.CreateDbContextAsync();
            var storedCashier = await verifyDb.Users.SingleAsync(u => u.Id == cashier1.Id);
            storedCashier.IsActive = false;
            await verifyDb.SaveChangesAsync();

            Assert.Throws<UnauthorizedAccessException>(() => reconnected.GetActiveCart(cashier1, br1Id));

            storedCashier.IsActive = true;
            await verifyDb.SaveChangesAsync();
        }

        // Workspace reset clears all drafts for business.
        reconnected.SaveActiveCart(cashier1, cart1, op1, br1Id);
        await onReset();
        Assert.Null(reconnected.GetActiveCart(keptAdminAfterReset, br1Id));
        Assert.Empty(reconnected.GetSuspendedCarts(keptAdminAfterReset, br1Id));
        if (verifyLiveDbDeactivation)
        {
            await using var postResetDb = await factory.CreateDbContextAsync();
            Assert.Empty(await postResetDb.PosCartDrafts.Where(d => d.BusinessId == biz1Id).ToListAsync());
        }
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("http://localhost/", "http://localhost/sales");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

#pragma warning disable BL0006
    private sealed class NoopRenderer : Renderer
    {
        public NoopRenderer(IServiceProvider services) : base(services, NullLoggerFactory.Instance) { }
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        public void AttachComponent(IComponent component) => AssignRootComponentId(component);
        protected override void HandleException(Exception exception) { }
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
    }
#pragma warning restore BL0006

    [Fact]
    public async Task SalesPage_AutoSavesRestoresSuspendsResumes_AndPreservesClientOperationIdAtCheckout()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tempDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"gastro-sales-p5-{Guid.NewGuid():N}"));
        try
        {
            var bridge = new PostgresWorkspaceBridge(factory);
            var tenants = new TenantService(factory);
            var tenantUsers = new TenantUserService(factory);
            var biz = await tenants.CreateBusinessAsync("principal", "Casa central");
            var branch = (await tenants.GetBranchesAsync(biz.Id)).Single();
            await tenantUsers.EnsureDefaultOwnerAsync(biz.Id);

            var storage = DataStorageService.CreatePostgresBacked();
            await bridge.InitializeWorkspaceAsync(storage, biz.Id, branch.Id, Path.Combine(tempDir.FullName, "data.json"));

            var userService = new UserService(storage);
            var auth = new AuthService(userService);
            Assert.True(auth.Login("admin", "admin"));

            var productService = new ProductService(storage);
            var categoryService = new ProductCategoryService(storage);
            var invoices = new InvoiceService(storage);
            var ingredients = new IngredientService(storage, invoices);
            invoices.SetIngredientService(ingredients);
            var recipes = new RecipeService(storage, invoices);
            var saleService = new SaleService(storage);
            saleService.SetRecipeService(recipes);
            saleService.SetIngredientService(ingredients);
            var cashService = new CashRegisterService(storage, saleService);
            cashService.Open(200m);

            var cartStore = new PostgresPosCartStore(factory);
            var product = productService.GetAll().First(p => p.IsActive);

            // Circuit 1: add product and suspend as "Mesa 3", then add another product and leave active.
            var renderer = new NoopRenderer(new ServiceCollection().BuildServiceProvider());
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            object CreateSalesPage()
            {
                var p = new GastroApp.Pages.Sales();
                var t = typeof(GastroApp.Pages.Sales);
                t.GetProperty("ProductService", flags)!.SetValue(p, productService);
                t.GetProperty("CategoryService", flags)!.SetValue(p, categoryService);
                t.GetProperty("SaleService", flags)!.SetValue(p, saleService);
                t.GetProperty("CashService", flags)!.SetValue(p, cashService);
                t.GetProperty("AuthService", flags)!.SetValue(p, auth);
                t.GetProperty("Navigation", flags)!.SetValue(p, new StubNavigationManager());
                t.GetProperty("CartStore", flags)!.SetValue(p, cartStore);
                renderer.AttachComponent(p);
                t.GetMethod("OnInitialized", flags)!.Invoke(p, null);
                return p;
            }

            var page1 = CreateSalesPage();
            var pageType = typeof(GastroApp.Pages.Sales);
            pageType.GetMethod("AddToCart", flags)!.Invoke(page1, [product]);
            var opIdBeforeReconnect = (Guid)pageType.GetField("currentSaleOperationId", flags)!.GetValue(page1)!;

            // Simulate circuit drop & fresh /sales load -> same cart & ClientOperationId restored!
            var page2 = CreateSalesPage();
            var restoredSale = (Sale)pageType.GetField("currentSale", flags)!.GetValue(page2)!;
            var opIdAfterReconnect = (Guid)pageType.GetField("currentSaleOperationId", flags)!.GetValue(page2)!;
            Assert.Single(restoredSale.Items);
            Assert.Equal(opIdBeforeReconnect, opIdAfterReconnect);

            // Suspend "Mesa 3", then resume it cleanly and complete checkout.
            pageType.GetMethod("SuspendCurrentCart", flags)!.Invoke(page2, ["Mesa 3"]);
            var suspendedList = (List<SuspendedPosCartSummary>)pageType.GetField("suspendedCarts", flags)!.GetValue(page2)!;
            var mesa3 = Assert.Single(suspendedList);
            Assert.Equal("Mesa 3", mesa3.Label);

            var page3 = CreateSalesPage();
            pageType.GetMethod("ResumeSuspendedCart", flags)!.Invoke(page3, [mesa3.Id]);
            var resumedSale = (Sale)pageType.GetField("currentSale", flags)!.GetValue(page3)!;
            Assert.Single(resumedSale.Items);
            Assert.Equal(opIdBeforeReconnect, (Guid)pageType.GetField("currentSaleOperationId", flags)!.GetValue(page3)!);

            var error = await renderer.Dispatcher.InvokeAsync(() =>
                (Task<string?>)pageType.GetMethod("CompleteSale", flags)!.Invoke(page3, [new List<SalePayment>
                {
                    new() { PaymentMethod = PaymentMethod.Cash, Amount = resumedSale.Total, ReceivedAmount = resumedSale.Total }
                }]));
            Assert.Null(error);

            // Active server cart cleared on checkout; sale stored with restored ClientOperationId (P5 + P12).
            Assert.Null(cartStore.GetActiveCart(auth.CurrentUser!, branch.Id));
            var storedSale = Assert.Single(storage.Sales);
            Assert.Equal(opIdBeforeReconnect, storedSale.ClientOperationId);
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }
}
