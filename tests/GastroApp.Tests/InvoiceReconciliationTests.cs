using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

public class InvoiceReconciliationTests
{
    private static (DataStorageService Storage, IngredientService Ingredients, InvoiceService Invoices, RecipeService Recipes, User Owner, User Cashier, Supplier Supplier, Ingredient Flour) CreateStack()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"gastro-test-{Guid.NewGuid():N}.json");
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
        users.Add(new User { Username = "caja", PasswordHash = "Clave123!", Role = UserRole.Cashier });
        var owner = users.GetByUsername("owner")!;
        var cashier = users.GetByUsername("caja")!;

        storage.BusinessSettings.TaxCondition = TaxCondition.ResponsableInscripto;
        var supplier = new Supplier
        {
            Id = storage.GetNextSupplierId(),
            Name = "Molino Sur",
            Cuit = "30712345671",
            TaxCondition = TaxCondition.ResponsableInscripto
        };
        storage.Suppliers.Add(supplier);

        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        var recipes = new RecipeService(storage, invoices);
        invoices.SetRecipeService(recipes);

        var flour = new Ingredient { Name = "Harina 000", Unit = "kg", CurrentStock = 0m, MinStock = 2m };
        ingredients.Add(flour, owner);

        return (storage, ingredients, invoices, recipes, owner, cashier, supplier, flour);
    }

    private static Invoice MakeFacturaA(int supplierId, int ingredientId, decimal qty, decimal unitPrice, DateTime date) => new()
    {
        Date = date,
        SupplierId = supplierId,
        Type = InvoiceType.A,
        Items =
        [
            new InvoiceItem
            {
                IngredientId = ingredientId,
                IngredientName = "Harina 000",
                Quantity = qty,
                Unit = "kg",
                UnitPrice = unitPrice,
                VatRate = 21m
            }
        ]
    };

    [Fact]
    public void Cancel_ReversesStock_RevertsCostAndRecalculatesRecipes_EvenIntoNegativeStock()
    {
        var (storage, ingredients, invoices, recipes, owner, _, supplier, flour) = CreateStack();

        var inv1 = MakeFacturaA(supplier.Id, flour.Id, 10m, 100m, DateTime.Today.AddDays(-2));
        invoices.Add(inv1, owner);

        var recipe = new Recipe
        {
            Name = "Pan Casero",
            Yield = 1,
            Ingredients = [new RecipeIngredient { IngredientId = flour.Id, IngredientName = flour.Name, Quantity = 1m, Unit = "kg" }]
        };
        recipes.Add(recipe);
        Assert.Equal(100m, recipe.UnitCost);

        var inv2 = MakeFacturaA(supplier.Id, flour.Id, 20m, 500m, DateTime.Today.AddDays(-1));
        invoices.Add(inv2, owner);
        recipes.RecalculateAllCosts();
        Assert.Equal(30m, flour.CurrentStock);
        Assert.Equal(500m, recipe.UnitCost);

        var cancelled = invoices.Cancel(inv2.Id, "  Error de carga  ", owner);
        Assert.Equal(InvoiceStatus.Cancelled, cancelled.Status);
        Assert.NotNull(cancelled.CancelledAt);
        Assert.Equal(owner.Id, cancelled.CancelledByUserId);
        Assert.Equal(owner.Username, cancelled.CancelledByUsername);
        Assert.Equal("Error de carga", cancelled.CancellationReason);

        Assert.Equal(10m, flour.CurrentStock);
        Assert.Equal(100m, invoices.GetLastPriceForIngredient(flour.Id));
        Assert.Single(invoices.GetPriceHistory(flour.Id));
        Assert.Equal(100m, recipe.UnitCost);

        var reversal = storage.StockMovements.Last();
        Assert.Equal(StockMovementType.InvoiceReversal, reversal.Type);
        Assert.Equal(-20m, reversal.Quantity);
        Assert.Equal(inv2.Id, reversal.InvoiceId);
        Assert.Equal(10m, reversal.ResultingStock);

        // Simulate consumption of 7 kg (leaving 3 kg), then cancel inv1 (10 kg) -> allows negative stock (-7 kg) + OutOfStock alert.
        ingredients.AdjustStock(flour.Id, 3m, "Consumo previo", owner);
        invoices.Cancel(inv1.Id, "Nota de crédito total", owner);
        Assert.Equal(-7m, flour.CurrentStock);
        Assert.Null(invoices.GetLastPriceForIngredient(flour.Id));
        Assert.Equal(0m, recipe.UnitCost);
        var alert = Assert.Single(ingredients.GetStockAlerts());
        Assert.Equal(StockAlertLevel.OutOfStock, alert.Level);
    }

    [Fact]
    public void Correct_AtomicallyReplacesInvoice_ReconcilesStockAndCosts_AndRollsBackInvalidReplacement()
    {
        var (storage, _, invoices, recipes, owner, cashier, supplier, flour) = CreateStack();

        var original = MakeFacturaA(supplier.Id, flour.Id, 10m, 100m, DateTime.Today.AddDays(-1));
        invoices.Add(original, owner);
        var recipe = new Recipe
        {
            Name = "Pan",
            Yield = 1,
            Ingredients = [new RecipeIngredient { IngredientId = flour.Id, IngredientName = flour.Name, Quantity = 1m, Unit = "kg" }]
        };
        recipes.Add(recipe);
        Assert.Equal(100m, recipe.UnitCost);

        // Invalid replacement (wrong InvoiceType C instead of A) aborts atomically without cancelling original.
        var badReplacement = new Invoice
        {
            Date = DateTime.Today,
            SupplierId = supplier.Id,
            Type = InvoiceType.C,
            Items = [new InvoiceItem { IngredientId = flour.Id, Quantity = 12m, Unit = "kg", UnitPrice = 150m }]
        };
        var movesBefore = storage.StockMovements.Count;
        Assert.Throws<InvalidOperationException>(() =>
            invoices.Correct(original.Id, badReplacement, "Corrección fallida", owner));
        Assert.Equal(InvoiceStatus.Active, original.Status);
        Assert.Equal(10m, flour.CurrentStock);
        Assert.Equal(movesBefore, storage.StockMovements.Count);

        // Valid replacement (12 kg at $150) reconciles stock (10 - 10 + 12 = 12) and recipe cost ($150).
        var goodReplacement = MakeFacturaA(supplier.Id, flour.Id, 12m, 150m, DateTime.Today);
        var replacement = invoices.Correct(original.Id, goodReplacement, "  Precio y kilos reales ", owner);

        Assert.Equal(InvoiceStatus.Cancelled, original.Status);
        Assert.Equal("Precio y kilos reales", original.CancellationReason);
        Assert.Equal(InvoiceStatus.Active, replacement.Status);
        Assert.Equal(original.Id, replacement.ReplacesInvoiceId);
        Assert.Equal(12m, flour.CurrentStock);
        Assert.Equal(150m, invoices.GetLastPriceForIngredient(flour.Id));
        Assert.Equal(150m, recipe.UnitCost);

        var lastTwo = storage.StockMovements.TakeLast(2).ToList();
        Assert.Equal(StockMovementType.InvoiceReversal, lastTwo[0].Type);
        Assert.Equal(-10m, lastTwo[0].Quantity);
        Assert.Equal(original.Id, lastTwo[0].InvoiceId);
        Assert.Equal(StockMovementType.InvoiceReceipt, lastTwo[1].Type);
        Assert.Equal(12m, lastTwo[1].Quantity);
        Assert.Equal(replacement.Id, lastTwo[1].InvoiceId);

        // Guardrails: blank reasons, already-cancelled, unauthorized actor.
        Assert.Throws<UnauthorizedAccessException>(() => invoices.Cancel(replacement.Id, "x", cashier));
        var blankCancel = Assert.Throws<InvalidOperationException>(() => invoices.Cancel(replacement.Id, "  ", owner));
        Assert.Equal("Debe indicar el motivo de la anulación de la factura.", blankCancel.Message);
        var blankCorrect = Assert.Throws<InvalidOperationException>(() => invoices.Correct(replacement.Id, MakeFacturaA(supplier.Id, flour.Id, 1m, 1m, DateTime.Today), "", owner));
        Assert.Equal("Debe indicar el motivo de la corrección de la factura.", blankCorrect.Message);

        var alreadyCancelledCancel = Assert.Throws<InvalidOperationException>(() => invoices.Cancel(original.Id, "dup", owner));
        Assert.Equal("La factura ya está anulada.", alreadyCancelledCancel.Message);
        var alreadyCancelledCorrect = Assert.Throws<InvalidOperationException>(() => invoices.Correct(original.Id, MakeFacturaA(supplier.Id, flour.Id, 1m, 1m, DateTime.Today), "dup", owner));
        Assert.Equal("No se puede corregir una factura que ya está anulada.", alreadyCancelledCorrect.Message);
    }
}
