using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

public class IdempotencyAndOfflineSyncTests
{
    private static (DataStorageService Storage, ProductService Products, RecipeService Recipes, SaleService Sales, CashRegisterService Cash, User Owner) CreateStack()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"gastro-idem-{Guid.NewGuid():N}.json");
        var storage = new DataStorageService(tempFile);
        storage.Users.Clear();
        storage.Products.Clear();
        storage.ProductCategories.Clear();
        storage.Ingredients.Clear();
        storage.Recipes.Clear();
        storage.Suppliers.Clear();
        storage.Invoices.Clear();
        storage.Sales.Clear();
        storage.SaleRefunds.Clear();
        storage.CashRegisters.Clear();
        storage.CashMovements.Clear();
        storage.CashCounts.Clear();
        storage.Summaries.Clear();
        storage.StockMovements.Clear();
        storage.StockCounts.Clear();

        var users = new UserService(storage);
        users.Add(new User { Username = "owner", PasswordHash = "Clave123!", Role = UserRole.Owner });
        var owner = storage.Users.Single();
        var products = new ProductService(storage);
        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        var recipes = new RecipeService(storage, invoices);
        var sales = new SaleService(storage);
        sales.SetRecipeService(recipes);
        sales.SetIngredientService(ingredients);
        var cash = new CashRegisterService(storage, sales);
        cash.Open(500m);

        return (storage, products, recipes, sales, cash, owner);
    }

    [Fact]
    public void SaleService_Add_WithClientOperationId_IsIdempotent_DetectsConflict_AndRejectsEmptyGuid()
    {
        var (storage, products, recipes, sales, _, owner) = CreateStack();

        var flour = new Ingredient { Id = storage.GetNextIngredientId(), Name = "Harina", Unit = "kg", CurrentStock = 1.0m };
        storage.Ingredients.Add(flour);
        var recipe = new Recipe
        {
            Name = "Pan",
            Yield = 1,
            Ingredients = [new RecipeIngredient { IngredientId = flour.Id, IngredientName = flour.Name, Quantity = 1.0m, Unit = "kg" }]
        };
        recipes.Add(recipe);

        var product = new Product { Name = "Pan", Price = 200m, RecipeId = recipe.Id };
        products.Add(product);

        var opId = Guid.NewGuid();
        var first = new Sale
        {
            ClientOperationId = opId,
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 200m, ReceivedAmount = 200m }]
        };
        sales.Add(first, owner);

        Assert.Single(storage.Sales);
        Assert.Equal(0m, flour.CurrentStock);
        var movementsAfterFirst = storage.StockMovements.Count;
        var cashMovementsAfterFirst = storage.CashMovements.Count;

        // Retry with the exact same ClientOperationId succeeds idempotently even though stock is now 0.
        var retry = new Sale
        {
            ClientOperationId = opId,
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 200m, ReceivedAmount = 200m }]
        };
        sales.Add(retry, owner);

        Assert.Equal(first.Id, retry.Id);
        Assert.Equal(first.Date, retry.Date);
        Assert.True(retry.IsStockConsumptionReliable);
        Assert.Single(storage.Sales);
        Assert.Equal(0m, flour.CurrentStock);
        Assert.Equal(movementsAfterFirst, storage.StockMovements.Count);
        Assert.Equal(cashMovementsAfterFirst, storage.CashMovements.Count);

        // Reusing the same ClientOperationId with a different payload must throw.
        var conflicting = new Sale
        {
            ClientOperationId = opId,
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 2 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 400m, ReceivedAmount = 400m }]
        };
        Assert.Throws<InvalidOperationException>(() => sales.Add(conflicting, owner));

        // Guid.Empty is rejected.
        var emptyOp = new Sale
        {
            ClientOperationId = Guid.Empty,
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 200m, ReceivedAmount = 200m }]
        };
        Assert.Throws<InvalidOperationException>(() => sales.Add(emptyOp, owner));
    }

    [Fact]
    public void SaleService_Add_WithOfflineSyncMetadata_PreservesClientRecordedAt_AndValidatesPairing()
    {
        var (_, products, _, sales, _, owner) = CreateStack();
        var product = new Product { Name = "Café", Price = 150m };
        products.Add(product);

        var offlineTime = DateTime.UtcNow.Date.AddDays(-2).AddHours(14);
        var offlineSale = new Sale
        {
            ClientOperationId = Guid.NewGuid(),
            RecordedOffline = true,
            ClientRecordedAt = offlineTime,
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 150m, ReceivedAmount = 150m }]
        };
        sales.Add(offlineSale, owner);

        Assert.True(offlineSale.RecordedOffline);
        Assert.Equal(offlineTime, BusinessClock.ToUtc(offlineSale.Date));
        Assert.Equal(offlineTime.AddHours(-3), offlineSale.Date);

        foreach (var outside in new[] { DateTime.UtcNow.AddDays(-SaleService.MaxPaperSaleDays - 1), DateTime.UtcNow.AddHours(1) })
        {
            offlineSale = new Sale
            {
                RecordedOffline = true, ClientRecordedAt = outside, Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
                Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 150m, ReceivedAmount = 150m }]
            };
            Assert.Contains("últimos", sales.ValidateSale(offlineSale).ErrorMessage);
        }

        // Missing ClientRecordedAt when RecordedOffline == true is invalid.
        var missingTimestamp = new Sale
        {
            ClientOperationId = Guid.NewGuid(),
            RecordedOffline = true,
            ClientRecordedAt = null,
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 150m, ReceivedAmount = 150m }]
        };
        Assert.False(sales.ValidateSale(missingTimestamp).IsValid);

        // Setting ClientRecordedAt without RecordedOffline == true is invalid.
        var nonOfflineTimestamp = new Sale
        {
            ClientOperationId = Guid.NewGuid(),
            RecordedOffline = false,
            ClientRecordedAt = offlineTime,
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 150m, ReceivedAmount = 150m }]
        };
        Assert.False(sales.ValidateSale(nonOfflineTimestamp).IsValid);
    }

    [Fact]
    public void SaleService_Refund_WithClientOperationId_IsIdempotent_AndDetectsConflict()
    {
        var (storage, products, _, sales, _, owner) = CreateStack();
        var product = new Product { Name = "Medialuna", Price = 100m };
        products.Add(product);

        var sale = new Sale
        {
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = 100m, Quantity = 2 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 200m, ReceivedAmount = 200m }]
        };
        sales.Add(sale, owner);

        var refundOp = Guid.NewGuid();
        var r1 = sales.Refund(
            sale.Id,
            "Sobrante",
            [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Disposition = RefundDisposition.Waste }],
            [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 100m }],
            owner,
            refundOp);

        var cashMovementsAfterFirst = storage.CashMovements.Count;

        // Idempotent replay with same ClientOperationId must return equivalent refund without second cash outflow.
        var r2 = sales.Refund(
            sale.Id,
            "Sobrante",
            [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Disposition = RefundDisposition.Waste }],
            [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 100m }],
            owner,
            refundOp);

        Assert.Equal(r1.Id, r2.Id);
        Assert.Equal(r1.Total, r2.Total);
        Assert.Single(storage.SaleRefunds);
        Assert.Equal(cashMovementsAfterFirst, storage.CashMovements.Count);

        // Same ClientOperationId with different refund quantity/reason must throw conflict.
        Assert.Throws<InvalidOperationException>(() => sales.Refund(
            sale.Id,
            "Otro motivo",
            [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Disposition = RefundDisposition.Waste }],
            [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 100m }],
            owner,
            refundOp));
    }

    [Fact]
    public void CashRegisterService_ManualMovement_AndClose_WithClientOperationId_AreIdempotent_AndDetectConflict()
    {
        var (storage, _, _, _, cash, owner) = CreateStack();
        var moveOp = Guid.NewGuid();

        cash.RecordManualMovement(CashMovementType.Income, 100m, "Cambio inicial", owner, moveOp);
        var countAfterFirst = storage.CashMovements.Count;
        Assert.Equal(600m, cash.GetExpectedCash(cash.GetCurrent()!.Id));

        // Duplicate call replays idempotently.
        cash.RecordManualMovement(CashMovementType.Income, 100m, "Cambio inicial", owner, moveOp);
        Assert.Equal(countAfterFirst, storage.CashMovements.Count);
        Assert.Equal(600m, cash.GetExpectedCash(cash.GetCurrent()!.Id));

        // Conflicting payload fails.
        Assert.Throws<InvalidOperationException>(() =>
            cash.RecordManualMovement(CashMovementType.Income, 200m, "Cambio inicial", owner, moveOp));

        var review = cash.GetCountReview();
        var closeOp = Guid.NewGuid();
        var summary1 = cash.Close(new CashCountRequest
        {
            ClientOperationId = closeOp,
            Review = review,
            Lines = [new CashCountLineInput(600m, 1)],
            Confirmed = true
        }, owner);

        // Retrying Close with same ClientOperationId succeeds idempotently even though register is closed.
        var summary2 = cash.Close(new CashCountRequest
        {
            ClientOperationId = closeOp,
            Review = review,
            Lines = [new CashCountLineInput(600m, 1)],
            Confirmed = true
        }, owner);

        Assert.Single(storage.CashCounts);
        Assert.Single(storage.Summaries);
        Assert.Equal(summary1.FinalCash, summary2.FinalCash);
        Assert.Equal(summary1.CashRegisterId, summary2.CashRegisterId);

        // Conflicting Close with same ClientOperationId throws.
        Assert.Throws<InvalidOperationException>(() => cash.Close(new CashCountRequest
        {
            ClientOperationId = closeOp,
            Review = review,
            Lines = [new CashCountLineInput(500m, 1)],
            Reason = "Diferencia",
            Confirmed = true
        }, owner));
    }
}
