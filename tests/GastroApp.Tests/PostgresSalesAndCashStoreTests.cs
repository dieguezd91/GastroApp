using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class PostgresSalesAndCashStoreTests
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

    [Fact]
    public async Task SalesAndCashMigration_EnforcesTenantBranchScoping_UniqueIdempotency_AndSingleCountPerRegister()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;
        await using var db = await factory.CreateDbContextAsync();

        var b1 = new Business { Slug = "bar-a", Name = "Bar A" };
        var b2 = new Business { Slug = "bar-b", Name = "Bar B" };
        db.Businesses.AddRange(b1, b2);
        await db.SaveChangesAsync();

        var br1 = new Branch { BusinessId = b1.Id, Code = "main", Name = "Main A", IsMain = true };
        var br2 = new Branch { BusinessId = b2.Id, Code = "main", Name = "Main B", IsMain = true };
        db.Branches.AddRange(br1, br2);
        await db.SaveChangesAsync();

        var opId = Guid.NewGuid();
        db.IdempotencyRecords.AddRange(
            new IdempotencyRecord
            {
                BusinessId = b1.Id,
                BranchId = br1.Id,
                OperationScope = "sale",
                ClientOperationId = opId,
                PayloadHash = "ABC",
                ResourceId = 1,
                CreatedAtUtc = DateTime.UtcNow
            },
            new IdempotencyRecord
            {
                BusinessId = b2.Id,
                BranchId = br2.Id,
                OperationScope = "sale",
                ClientOperationId = opId,
                PayloadHash = "ABC",
                ResourceId = 1,
                CreatedAtUtc = DateTime.UtcNow
            });
        await db.SaveChangesAsync();

        // Duplicate (BusinessId, OperationScope, ClientOperationId) must fail at SQL level.
        db.IdempotencyRecords.Add(new IdempotencyRecord
        {
            BusinessId = b1.Id,
            BranchId = br1.Id,
            OperationScope = "sale",
            ClientOperationId = opId,
            PayloadHash = "ABC",
            ResourceId = 1,
            CreatedAtUtc = DateTime.UtcNow
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        var register = new CashRegister
        {
            BusinessId = b1.Id,
            BranchId = br1.Id,
            OpenDate = DateTime.UtcNow,
            InitialAmount = 100m,
            IsOpen = false,
            CloseDate = DateTime.UtcNow,
            ExpectedAmount = 100m,
            FinalAmount = 100m
        };
        Assert.IsAssignableFrom<IBranchScoped>(register);
        db.CashRegisters.Add(register);
        await db.SaveChangesAsync();

        db.CashCounts.Add(new CashCount
        {
            BusinessId = b1.Id,
            BranchId = br1.Id,
            CashRegisterId = register.Id,
            CountedAt = DateTime.UtcNow,
            UserId = 1,
            Username = "owner",
            ExpectedAmount = 100m,
            CountedAmount = 100m,
            Difference = 0m
        });
        await db.SaveChangesAsync();

        // Unique CashCounts.CashRegisterId rejects second count on same register.
        db.CashCounts.Add(new CashCount
        {
            BusinessId = b1.Id,
            BranchId = br1.Id,
            CashRegisterId = register.Id,
            CountedAt = DateTime.UtcNow,
            UserId = 1,
            Username = "owner",
            ExpectedAmount = 100m,
            CountedAmount = 100m,
            Difference = 0m
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task PostgresSalesAndCashStore_ExecutesTransactionalFlow_Idempotency_Refunds_Close_AndLivePermissions()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var users = new TenantUserService(factory);
        var catalog = new PostgresCatalogAndPurchasingStore(factory);
        var store = new PostgresSalesAndCashStore(factory);

        var biz = await tenants.CreateBusinessAsync("cafe-central", "Café Central", TaxCondition.ResponsableInscripto);
        var branch = (await tenants.GetBranchesAsync(biz.Id)).Single();
        var owner = await users.EnsureDefaultOwnerAsync(biz.Id);

        var flour = await catalog.CreateIngredientAsync(biz.Id, branch.Id, "Harina 000", "kg");
        var supplier = await catalog.CreateSupplierAsync(biz.Id, "Molino", "30-71234567-1", TaxCondition.ResponsableInscripto);
        // Stock = 1 kg
        var invoice = await catalog.RegisterInvoiceAsync(biz.Id, branch.Id, new Invoice
        {
            SupplierId = supplier.Id,
            Type = InvoiceType.A,
            InvoiceNumber = "A-0001-00000010",
            Items = [new InvoiceItem { IngredientId = flour.Id, IngredientName = flour.Name, Quantity = 1m, Unit = "kg", UnitPrice = 100m, VatRate = 21m }]
        }, owner);

        // Recipe requires 2 kg per 4 units (0.5 kg per sold unit). Stock = 1 kg -> max 2 sold units!
        var recipe = await catalog.CreateRecipeAsync(
            biz.Id,
            "Medialunas",
            yield: 4,
            [new RecipeIngredient { IngredientId = flour.Id, IngredientName = flour.Name, Quantity = 2m, Unit = "kg" }]);
        var product = await catalog.CreateProductAsync(biz.Id, "Medialuna", price: 150m, recipeId: recipe.Id);

        var register = await store.OpenRegisterAsync(biz.Id, branch.Id, initialAmount: 200m, owner);
        var moveOpId = Guid.NewGuid();
        await store.RecordManualMovementAsync(biz.Id, branch.Id, CashMovementType.Income, 50m, "Cambio", owner, moveOpId);
        await store.RecordManualMovementAsync(biz.Id, branch.Id, CashMovementType.Income, 50m, "Cambio", owner, moveOpId);

        // Checkout 2 units -> consumes 2 * (2 / 4) = 1.0 kg; stock drops to 0.
        var saleOpId = Guid.NewGuid();
        var offlineTime = new DateTime(2026, 11, 25, 11, 15, 0, DateTimeKind.Utc);
        var sale = await store.CompleteSaleAsync(biz.Id, branch.Id, new Sale
        {
            ClientOperationId = saleOpId,
            RecordedOffline = true,
            ClientRecordedAt = offlineTime,
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = 150m, Quantity = 2 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 300m, ReceivedAmount = 300m }]
        }, owner);

        Assert.Equal(offlineTime, sale.Date);
        Assert.True(sale.RecordedOffline);
        Assert.True(sale.IsStockConsumptionReliable);

        // Idempotent retry even when stock is now 0!
        var replayed = await store.CompleteSaleAsync(biz.Id, branch.Id, new Sale
        {
            ClientOperationId = saleOpId,
            RecordedOffline = true,
            ClientRecordedAt = offlineTime,
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = 150m, Quantity = 2 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 300m, ReceivedAmount = 300m }]
        }, owner);
        Assert.Equal(sale.Id, replayed.Id);

        // Conflicting ClientOperationId rejects.
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteSaleAsync(biz.Id, branch.Id, new Sale
        {
            ClientOperationId = saleOpId,
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = 150m, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 150m, ReceivedAmount = 150m }]
        }, owner));

        // Partial Restock refund of 1 unit -> restores 0.5 kg and refunds $150 Cash.
        var refundOpId = Guid.NewGuid();
        var refund1 = await store.RefundSaleAsync(
            biz.Id, branch.Id, sale.Id, "Sobrante",
            [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Disposition = RefundDisposition.Restock }],
            [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 150m }],
            owner,
            refundOpId);
        var refund2 = await store.RefundSaleAsync(
            biz.Id, branch.Id, sale.Id, "Sobrante",
            [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Disposition = RefundDisposition.Restock }],
            [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 150m }],
            owner,
            refundOpId);
        Assert.Equal(refund1.Id, refund2.Id);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var storedFlour = await db.Ingredients.SingleAsync(i => i.Id == flour.Id);
            Assert.Equal(0.5m, storedFlour.CurrentStock);
            Assert.Single(await db.Sales.Where(s => s.BusinessId == biz.Id).ToListAsync());
            Assert.Single(await db.SaleRefunds.Where(r => r.BusinessId == biz.Id).ToListAsync());
        }

        // Expected cash = 200 (initial) + 50 (income) + 300 (sale) - 150 (refund) = 400.
        var staleReview = new CashCountReview(register.Id, 200m, 0, 0);
        await Assert.ThrowsAsync<CashCountReviewOutdatedException>(() => store.CloseRegisterAsync(biz.Id, branch.Id, new CashCountRequest
        {
            Review = staleReview,
            Lines = [new CashCountLineInput(400m, 1)],
            Confirmed = true
        }, owner));

        var currentReview = await store.GetCountReviewAsync(biz.Id, branch.Id);
        Assert.Equal(400m, currentReview.ExpectedAmount);

        var closeOpId = Guid.NewGuid();
        var summary1 = await store.CloseRegisterAsync(biz.Id, branch.Id, new CashCountRequest
        {
            ClientOperationId = closeOpId,
            Review = currentReview,
            Lines = [new CashCountLineInput(400m, 1)],
            Confirmed = true
        }, owner);
        var summary2 = await store.CloseRegisterAsync(biz.Id, branch.Id, new CashCountRequest
        {
            ClientOperationId = closeOpId,
            Review = currentReview,
            Lines = [new CashCountLineInput(400m, 1)],
            Confirmed = true
        }, owner);
        Assert.Equal(summary1.FinalCash, summary2.FinalCash);
        Assert.Equal(400m, summary1.FinalCash);

        // Live permission enforcement: deactivating user in DB must block previously cached actor on both stores.
        await using (var db = await factory.CreateDbContextAsync())
        {
            var storedOwner = await db.Users.SingleAsync(u => u.Id == owner.Id);
            storedOwner.IsActive = false;
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            store.OpenRegisterAsync(biz.Id, branch.Id, 100m, owner));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            catalog.CancelInvoiceAsync(biz.Id, branch.Id, invoice.Id, "Deactivated actor check", owner));
    }
}
