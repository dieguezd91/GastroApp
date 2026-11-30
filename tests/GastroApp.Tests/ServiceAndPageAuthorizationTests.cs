using System.Reflection;
using GastroApp.Models;
using GastroApp.Pages;
using GastroApp.Services;
using Microsoft.AspNetCore.Components;

namespace GastroApp.Tests;

public class ServiceAndPageAuthorizationTests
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

    private static (DataStorageService Storage, UserService Users, SaleService Sales, CashRegisterService Cash, SaleHistoryService SaleHistory, IngredientService Ingredients, ProductService Products, BusinessSettingsService BusinessSettings, DataResetService Reset) CreateServices()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"gastro-test-{Guid.NewGuid():N}.json");
        var storage = new DataStorageService(tempFile);
        storage.Users.Clear();
        storage.Products.Clear();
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
        var products = new ProductService(storage);
        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        var recipes = new RecipeService(storage, invoices);
        var sales = new SaleService(storage);
        sales.SetIngredientService(ingredients);
        sales.SetRecipeService(recipes);
        var cash = new CashRegisterService(storage, sales);
        var saleHistory = new SaleHistoryService(storage);
        var businessSettings = new BusinessSettingsService(storage, recipes);
        var reset = new DataResetService(storage);

        storage.Products.Add(new Product { Id = storage.GetNextProductId(), Name = "Café", Price = 100m, IsActive = true });
        return (storage, users, sales, cash, saleHistory, ingredients, products, businessSettings, reset);
    }

    private static AuthService LoggedIn(UserService users, string username, string password)
    {
        var auth = new AuthService(users);
        Assert.True(auth.Login(username, password));
        return auth;
    }

    [Fact]
    public void Manager_CanRunOperationalActions_ButIsDeniedFiscalSettingsAndDataReset()
    {
        var (storage, users, sales, cash, saleHistory, ingredients, _, businessSettings, reset) = CreateServices();
        users.Add(new User { Username = "mgr", PasswordHash = "Clave123!", Role = UserRole.Manager });
        var mgr = users.GetByUsername("mgr")!;

        cash.Open(100m);
        cash.AddManualMovement(CashMovementType.Income, 50m, "Cambio", mgr);
        Assert.NotNull(cash.GetHistory(new CashHistoryFilter(), mgr));
        Assert.NotNull(saleHistory.GetHistory(new SaleHistoryFilter(), mgr));

        var ingredient = new Ingredient { Name = "Azúcar", Unit = "kg", CurrentStock = 0m };
        ingredients.Add(ingredient, mgr);
        ingredients.AdjustStock(ingredient.Id, 5m, "Conteo", mgr);

        Assert.Throws<UnauthorizedAccessException>(() => businessSettings.SetTaxCondition(TaxCondition.Monotributista, mgr));
        Assert.Throws<UnauthorizedAccessException>(() => reset.ResetAll(mgr));

        // Page-level guards redirect Manager to /unauthorized on FiscalSettings and DataReset.
        var mgrAuth = LoggedIn(users, "mgr", "Clave123!");
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        var fiscalPage = new FiscalSettings();
        var nav1 = new TestNavigation();
        typeof(FiscalSettings).GetProperty("AuthService", flags)!.SetValue(fiscalPage, mgrAuth);
        typeof(FiscalSettings).GetProperty("Navigation", flags)!.SetValue(fiscalPage, nav1);
        typeof(FiscalSettings).GetMethod("SaveCondition", flags)!.Invoke(fiscalPage, null);
        Assert.Equal("/unauthorized", nav1.Destination);

        var resetPage = new DataReset();
        var nav2 = new TestNavigation();
        typeof(DataReset).GetProperty("AuthService", flags)!.SetValue(resetPage, mgrAuth);
        typeof(DataReset).GetProperty("Navigation", flags)!.SetValue(resetPage, nav2);
        typeof(DataReset).GetMethod("ResetData", flags)!.Invoke(resetPage, null);
        Assert.Equal("/unauthorized", nav2.Destination);
    }

    [Fact]
    public void Cashier_CanSellAndManageCash_ButIsDeniedHistoryStockAndSettings()
    {
        var (storage, users, sales, cash, saleHistory, ingredients, products, businessSettings, reset) = CreateServices();
        users.Add(new User { Username = "cajero", PasswordHash = "Clave123!", Role = UserRole.Cashier });
        var cashier = users.GetByUsername("cajero")!;
        var product = storage.Products.First();

        cash.Open(100m);
        cash.AddManualMovement(CashMovementType.Income, 20m, "Fondo", cashier);

        var sale = new Sale
        {
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = product.Price, ReceivedAmount = product.Price }]
        };
        sales.Add(sale, cashier);
        Assert.True(sale.Id > 0);

        Assert.Throws<UnauthorizedAccessException>(() => cash.GetHistory(new CashHistoryFilter(), cashier));
        Assert.Throws<UnauthorizedAccessException>(() => saleHistory.GetHistory(new SaleHistoryFilter(), cashier));
        Assert.Throws<UnauthorizedAccessException>(() => sales.Cancel(sale.Id, "Error", cashier));
        Assert.Throws<UnauthorizedAccessException>(() => ingredients.Add(new Ingredient { Name = "Sal", Unit = "kg" }, cashier));
        Assert.Throws<UnauthorizedAccessException>(() => products.SyncCostFromRecipe(product.Id, cashier));
        Assert.Throws<UnauthorizedAccessException>(() => businessSettings.SetTaxCondition(TaxCondition.Exento, cashier));
        Assert.Throws<UnauthorizedAccessException>(() => reset.ResetAll(cashier));
    }

    [Theory]
    [InlineData(UserRole.Waiter)]
    [InlineData(UserRole.Kitchen)]
    public void WaiterAndKitchen_AreDeniedPosSales_InServiceAndPage(UserRole role)
    {
        var (storage, users, sales, cash, _, _, _, _, _) = CreateServices();
        users.Add(new User { Username = "staff", PasswordHash = "Clave123!", Role = role });
        var staff = users.GetByUsername("staff")!;
        var product = storage.Products.First();
        cash.Open(100m);

        var sale = new Sale
        {
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = product.Price, ReceivedAmount = product.Price }]
        };

        var ex = Assert.Throws<UnauthorizedAccessException>(() => sales.Add(sale, staff));
        Assert.Equal("Tu rol no tiene permiso para registrar ventas en el punto de venta.", ex.Message);

        var auth = LoggedIn(users, "staff", "Clave123!");
        var salesPage = new Sales();
        var nav = new TestNavigation();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        typeof(Sales).GetProperty("AuthService", flags)!.SetValue(salesPage, auth);
        typeof(Sales).GetProperty("Navigation", flags)!.SetValue(salesPage, nav);
        typeof(Sales).GetMethod("CompleteSale", flags)!.Invoke(salesPage, new object?[] { new List<SalePayment>() });
        Assert.Equal("/unauthorized", nav.Destination);
    }

    [Fact]
    public void InactiveUser_IsRejectedAcrossServicesAndAuth()
    {
        var (storage, users, sales, cash, _, _, _, _, _) = CreateServices();
        users.Add(new User { Username = "owner", PasswordHash = "Clave123!", Role = UserRole.Owner });
        var owner = users.GetByUsername("owner")!;
        var auth = LoggedIn(users, "owner", "Clave123!");
        Assert.True(auth.IsAuthenticated);

        owner.IsActive = false;
        Assert.False(auth.IsAuthenticated);
        Assert.Throws<UnauthorizedAccessException>(() => storage.RequireLivePermission(owner, Permission.ManageCash));

        cash.Open(50m);
        var product = storage.Products.First();
        var sale = new Sale
        {
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = product.Price, ReceivedAmount = product.Price }]
        };
        Assert.Throws<UnauthorizedAccessException>(() => sales.Add(sale, owner));
    }
}
