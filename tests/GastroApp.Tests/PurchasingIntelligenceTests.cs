using System.Reflection;
using GastroApp.Models;
using GastroApp.Pages;
using GastroApp.Services;
using Microsoft.AspNetCore.Components;

namespace GastroApp.Tests;

public class PurchasingIntelligenceTests
{
    private sealed class TestNavigation : NavigationManager
    {
        public string? Destination { get; private set; }
        public TestNavigation() { Initialize("http://localhost/", "http://localhost/"); }
        protected override void NavigateToCore(string uri, bool forceLoad)
        {
            if (forceLoad) throw new InvalidOperationException("forced reload not allowed");
            Destination = uri;
        }
    }
    private static (DataStorageService Storage, IngredientService Ingredients, InvoiceService Invoices, RecipeService Recipes, ProductService Products, SaleService Sales, PurchasingIntelligenceService Intelligence, User Owner) CreateStack()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"gastro-m16-{Guid.NewGuid():N}.json");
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

        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        var recipes = new RecipeService(storage, invoices);
        invoices.SetRecipeService(recipes);
        new BusinessSettingsService(storage, recipes).SetTaxCondition(TaxCondition.ResponsableInscripto, owner);

        var products = new ProductService(storage);
        var sales = new SaleService(storage);
        sales.SetRecipeService(recipes);
        sales.SetIngredientService(ingredients);
        new CashRegisterService(storage, sales).Open(100m);

        var intelligence = new PurchasingIntelligenceService(storage, ingredients, recipes);
        return (storage, ingredients, invoices, recipes, products, sales, intelligence, owner);
    }

    private static Supplier AddSupplier(DataStorageService storage, string name, string cuit, TaxCondition condition = TaxCondition.ResponsableInscripto)
    {
        var supplier = new Supplier
        {
            Id = storage.GetNextSupplierId(),
            Name = name,
            Cuit = cuit,
            TaxCondition = condition
        };
        storage.Suppliers.Add(supplier);
        return supplier;
    }

    private static Invoice AddInvoice(
        InvoiceService invoices,
        Supplier supplier,
        User owner,
        DateTime date,
        InvoiceType type,
        params (Ingredient Ingredient, decimal Qty, decimal UnitPrice, decimal? VatRate)[] lines)
    {
        var inv = new Invoice
        {
            Date = date,
            SupplierId = supplier.Id,
            InvoiceNumber = $"{type}-0001-{date:MMdd}",
            Type = type,
            Items = lines.Select(l => new InvoiceItem
            {
                IngredientId = l.Ingredient.Id,
                IngredientName = l.Ingredient.Name,
                Quantity = l.Qty,
                Unit = l.Ingredient.Unit,
                UnitPrice = l.UnitPrice,
                VatRate = l.VatRate
            }).ToList()
        };
        invoices.Add(inv, owner);
        return inv;
    }

    [Fact]
    public void SupplierPriceHistory_AndComparison_UseFiscalUnitCost_ExcludeCancelled_AndFlagBestPrice()
    {
        var (storage, ingredients, invoices, _, _, _, intelligence, owner) = CreateStack();
        var s1 = AddSupplier(storage, "Molino Uno", "30712345671", TaxCondition.ResponsableInscripto);
        var s2 = AddSupplier(storage, "Distribuidora Dos", "20234567893", TaxCondition.Monotributista);

        var harina = new Ingredient { Name = "Harina", Unit = "kg", CurrentStock = 0m };
        ingredients.Add(harina, owner);

        // Responsable Inscripto business: Factura A uses net price (1000), Factura C uses final price (950).
        AddInvoice(invoices, s1, owner, new DateTime(2026, 11, 1), InvoiceType.A, (harina, 10m, 1000m, 21m));
        var invCancelled = AddInvoice(invoices, s1, owner, new DateTime(2026, 11, 5), InvoiceType.A, (harina, 10m, 2000m, 21m));
        invoices.Cancel(invCancelled.Id, "Error de carga", owner);
        AddInvoice(invoices, s1, owner, new DateTime(2026, 11, 10), InvoiceType.A, (harina, 10m, 1200m, 21m));
        AddInvoice(invoices, s2, owner, new DateTime(2026, 11, 12), InvoiceType.C, (harina, 5m, 950m, null));

        var history = intelligence.GetSupplierPriceHistory(harina.Id);
        Assert.Equal(3, history.Count); // Cancelled excluded
        Assert.Equal(950m, history[0].UnitCost); // Newest first (s2)
        Assert.Equal(1200m, history[1].UnitCost); // s1 Nov 10
        Assert.Equal(1000m, history[1].PreviousSupplierUnitCost);
        Assert.Equal(20m, history[1].ChangePercent);

        var comparison = intelligence.GetSupplierPriceComparison(harina.Id);
        Assert.Equal(2, comparison.Count);
        var best = comparison.Single(c => c.SupplierId == s2.Id);
        var other = comparison.Single(c => c.SupplierId == s1.Id);
        Assert.True(best.IsBestPrice);
        Assert.False(other.IsBestPrice);
        Assert.Equal(1000m, other.MinUnitCost);
        Assert.Equal(1200m, other.MaxUnitCost);
    }

    [Fact]
    public void PriceIncreaseAlerts_DetectHikes_AndPropagateMarginErosionThroughSubRecipes()
    {
        var (storage, ingredients, invoices, recipes, products, _, intelligence, owner) = CreateStack();
        var s1 = AddSupplier(storage, "Lácteos Sur", "30712345671", TaxCondition.ResponsableInscripto);

        var crema = new Ingredient { Name = "Crema", Unit = "lt", CurrentStock = 0m };
        ingredients.Add(crema, owner);

        AddInvoice(invoices, s1, owner, new DateTime(2026, 11, 1), InvoiceType.A, (crema, 10m, 1000m, 21m));

        var ganache = new Recipe
        {
            Name = "Ganache",
            Yield = 2,
            Ingredients = [new RecipeIngredient { IngredientId = crema.Id, IngredientName = crema.Name, Quantity = 1m, Unit = "lt" }]
        };
        recipes.Add(ganache); // UnitCost = 500

        var torta = new Recipe
        {
            Name = "Torta Chocolate",
            Yield = 1,
            SubRecipes = [new RecipeSubRecipe { SubRecipeId = ganache.Id, Quantity = 1m }]
        };
        recipes.Add(torta); // UnitCost = 500

        // Price 1000 -> initially 50% margin (>= 30%).
        var tortaProd = new Product { Name = "Torta Chocolate", Price = 1000m, Cost = 500m, RecipeId = torta.Id, IsActive = true };
        products.Add(tortaProd);

        // Increase Crema from 1000 to 1600 (+60%) -> Ganache UnitCost = 800, Torta UnitCost = 800 -> Margin = (1000-800)/1000 = 20% (< 30%)!
        AddInvoice(invoices, s1, owner, new DateTime(2026, 11, 15), InvoiceType.A, (crema, 10m, 1600m, 21m));

        var alerts = intelligence.GetPriceIncreaseAlerts(thresholdPercent: 10m, targetMarginPercent: 30m);
        var alert = Assert.Single(alerts);
        Assert.Equal(60m, alert.IncreasePercent);
        Assert.Contains("Ganache", alert.AffectedRecipeNames);
        Assert.Contains("Torta Chocolate", alert.AffectedRecipeNames);

        var eroded = Assert.Single(alert.LowMarginProducts);
        Assert.Equal(tortaProd.Id, eroded.ProductId);
        Assert.Equal(20m, eroded.MarginPercent);
    }

    [Fact]
    public void SuggestedPurchaseOrder_GroupsByUsualSupplier_AppliesRounding_AndFormatsTextAndCsv()
    {
        var (storage, ingredients, invoices, recipes, products, sales, intelligence, owner) = CreateStack();
        var sA = AddSupplier(storage, "Proveedor Alfa", "30712345671", TaxCondition.ResponsableInscripto);
        var sB = AddSupplier(storage, "Proveedor Beta", "20234567893", TaxCondition.Monotributista);

        // 1. MinStock-only ingredient (usual supplier sA by frequency: 2 invoices vs 1)
        var harina = new Ingredient { Name = "Harina", Unit = "kg", MinStock = 10m, IsActive = true };
        // 2. Consumption-driven ingredient (no supplier yet -> "Sin proveedor habitual", manual count + sale consumption)
        var huevos = new Ingredient { Name = "Huevos", Unit = "unidad", MinStock = 2m, IsActive = true };
        // 3. Plenty of stock -> excluded
        var sal = new Ingredient { Name = "Sal", Unit = "kg", MinStock = 1m, IsActive = true };
        // 4. Inactive -> excluded
        var trufa = new Ingredient { Name = "Trufa", Unit = "gr", MinStock = 50m, IsActive = false };

        ingredients.Add(harina, owner);
        ingredients.Add(huevos, owner);
        ingredients.Add(sal, owner);
        ingredients.Add(trufa, owner);

        AddInvoice(invoices, sA, owner, new DateTime(2026, 11, 1), InvoiceType.A, (harina, 2m, 500m, 21m));
        AddInvoice(invoices, sA, owner, new DateTime(2026, 11, 2), InvoiceType.A, (harina, 1m, 550m, 21m));
        AddInvoice(invoices, sB, owner, new DateTime(2026, 11, 5), InvoiceType.C, (harina, 1m, 520m, null));
        AddInvoice(invoices, sB, owner, new DateTime(2026, 11, 5), InvoiceType.C, (sal, 50m, 100m, null));

        // Add stock to Huevos manually and record net sale consumption of 10 units over 7 days (avg = 10/7).
        ingredients.AdjustStock(huevos.Id, 12m, "Conteo", owner);
        var omeletteRecipe = new Recipe
        {
            Name = "Omelette",
            Yield = 1,
            Ingredients = [new RecipeIngredient { IngredientId = huevos.Id, IngredientName = huevos.Name, Quantity = 5m, Unit = "unidad" }]
        };
        recipes.Add(omeletteRecipe);
        var omeletteProduct = new Product { Name = "Omelette", Price = 500m, RecipeId = omeletteRecipe.Id, IsActive = true };
        products.Add(omeletteProduct);

        sales.Add(new Sale
        {
            Items = [new SaleItem { ProductId = omeletteProduct.Id, ProductName = omeletteProduct.Name, Price = 500m, Quantity = 2 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 1000m, ReceivedAmount = 1000m }]
        }, owner);
        // Huevos now at 2m stock, MinStock = 2m, 7d consumption = 10 -> 7d projectedNeed = 10 -> Target = 12 -> Suggested = 10 unidad.

        var order = intelligence.BuildSuggestedPurchaseOrder(consumptionDays: 7, targetCoverageDays: 7, asOf: DateTime.Today);

        Assert.Equal(2, order.TotalItemCount);
        Assert.Equal(2, order.Groups.Count);

        var alfaGroup = order.Groups.Single(g => g.SupplierId == sA.Id);
        var harinaItem = Assert.Single(alfaGroup.Items);
        Assert.Equal(6m, harinaItem.SuggestedQuantity); // MinStock 10 - Stock 4 = 6
        Assert.Equal(550m, harinaItem.EstimatedUnitCost); // Usual supplier sA latest cost
        Assert.Equal(3300m, alfaGroup.EstimatedTotal);

        var noSupGroup = order.Groups.Single(g => g.SupplierId == null);
        Assert.Equal("Sin proveedor habitual", noSupGroup.SupplierName);
        var huevosItem = Assert.Single(noSupGroup.Items);
        Assert.Equal(10m, huevosItem.SuggestedQuantity);
        Assert.True(noSupGroup.HasUnknownPrices);

        var text = intelligence.FormatSupplierOrderText(alfaGroup, order.AsOfDate, new Dictionary<int, decimal> { [harina.Id] = 8m });
        Assert.Contains("Proveedor Alfa", text);
        Assert.Contains("8 kg", text);

        var csv = intelligence.FormatSuggestedOrderCsv(order);
        Assert.Contains("Proveedor;Ingrediente;Unidad;Stock actual;Stock minimo;Consumo periodo;Cantidad sugerida;Costo unitario estimado;Subtotal estimado;Motivo", csv);
        Assert.Contains("Proveedor Alfa;Harina", csv);
    }

    [Fact]
    public void PlanAccessService_RoutesPurchasingPathsToRecipesAndCostsModule()
    {
        Assert.Equal(AppModule.RecipesAndCosts, PlanAccessService.ResolveModuleForPath("/purchasing/prices"));
        Assert.Equal(AppModule.RecipesAndCosts, PlanAccessService.ResolveModuleForPath("purchasing/suggested"));
    }

    [Fact]
    public async Task PurchasingIntelligencePages_RedirectUnauthenticatedToLogin_AndCashierToUnauthorized()
    {
        var (storage, _, _, _, _, _, _, _) = CreateStack();
        var users = new UserService(storage);
        users.Add(new User { Username = "cajero", PasswordHash = "Clave123!", Role = UserRole.Cashier });

        var anonAuth = new AuthService(users);
        var cashierAuth = new AuthService(users);
        Assert.True(cashierAuth.Login("cajero", "Clave123!"));

        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        foreach (var pageType in new[] { typeof(PurchasingPriceHistory), typeof(SuggestedPurchaseOrderPage) })
        {
            var anonPage = Activator.CreateInstance(pageType)!;
            var nav1 = new TestNavigation();
            pageType.GetProperty("AuthService", flags)!.SetValue(anonPage, anonAuth);
            pageType.GetProperty("Navigation", flags)!.SetValue(anonPage, nav1);
            await (Task)pageType.GetMethod("OnInitializedAsync", flags)!.Invoke(anonPage, null)!;
            Assert.Equal("/login", nav1.Destination);

            var cashierPage = Activator.CreateInstance(pageType)!;
            var nav2 = new TestNavigation();
            pageType.GetProperty("AuthService", flags)!.SetValue(cashierPage, cashierAuth);
            pageType.GetProperty("Navigation", flags)!.SetValue(cashierPage, nav2);
            await (Task)pageType.GetMethod("OnInitializedAsync", flags)!.Invoke(cashierPage, null)!;
            Assert.Equal("/unauthorized", nav2.Destination);
        }
    }
}
