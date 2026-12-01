using System.Reflection;
using System.Text.Json;
using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Pages;
using GastroApp.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class BusinessSettingsAndOptionsTests
{
    private sealed class TestNavigation : NavigationManager
    {
        public string? Destination { get; private set; }
        public TestNavigation() { Initialize("http://localhost/", "http://localhost/"); }
        protected override void NavigateToCore(string uri, bool forceLoad) => Destination = uri;
    }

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

    private static (DataStorageService Storage, BusinessSettingsService BusinessSettings, User Owner, User Manager) CreateStack()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"gastro-c1-{Guid.NewGuid():N}.json");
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
        users.Add(new User { Username = "mgr", PasswordHash = "Clave123!", Role = UserRole.Manager });
        var owner = storage.Users.Single(u => u.Username == "owner");
        var manager = storage.Users.Single(u => u.Username == "mgr");

        var recipes = new RecipeService(storage, new InvoiceService(storage));
        var businessSettings = new BusinessSettingsService(storage, recipes);
        return (storage, businessSettings, owner, manager);
    }

    [Fact]
    public void BusinessOperationalSettings_ValidatesRules_EnforcesPermissions_AndComputesFeesAndChecklist()
    {
        var (storage, settings, owner, manager) = CreateStack();

        var op = new BusinessOperationalSettings
        {
            CommercialName = "Café Central",
            Address = "Av. Corrientes 1234",
            Phone = "11-5555-1234",
            EnableCounter = true,
            EnableSalon = true,
            EnabledPaymentMethods = [PaymentMethod.Cash, PaymentMethod.MercadoPago],
            PaymentMethodFees =
            [
                new PaymentMethodFeeRule { PaymentMethod = PaymentMethod.MercadoPago, PercentageFee = 3.5m, FixedFee = 50m }
            ],
            ChannelFees =
            [
                new SalesChannelFeeRule { Channel = SalesChannel.DeliveryApp, Label = "PedidosYa", PercentageFee = 18m, FixedFee = 0m }
            ],
            RequireSupervisorPinForDiscounts = true,
            MaxCashierDiscountPercent = 10m,
            DefaultOpeningCash = 5000m
        };

        Assert.Throws<UnauthorizedAccessException>(() => settings.UpdateOperationalSettings(op, manager));

        settings.UpdateOperationalSettings(op, owner);
        Assert.Equal("Café Central", settings.OperationalSettings.CommercialName);
        Assert.True(settings.OperationalSettings.RequireSupervisorPinForDiscounts);

        // Payment fee: 1000 * 3.5% + 50 = 85; Cash has no rule -> 0
        Assert.Equal(85m, settings.CalculatePaymentFee(PaymentMethod.MercadoPago, 1000m));
        Assert.Equal(0m, settings.CalculatePaymentFee(PaymentMethod.Cash, 1000m));
        Assert.Equal(180m, settings.CalculateChannelFee(SalesChannel.DeliveryApp, 1000m));

        // Invalid: zero modalities or zero payment methods or fee > 100 rejected without mutating
        Assert.Throws<InvalidOperationException>(() =>
        {
            var bad = op.Clone();
            bad.EnableCounter = false;
            bad.EnableSalon = false;
            settings.UpdateOperationalSettings(bad, owner);
        });
        Assert.Throws<InvalidOperationException>(() =>
        {
            var bad = op.Clone();
            bad.EnabledPaymentMethods.Clear();
            settings.UpdateOperationalSettings(bad, owner);
        });

        // Checklist reflects incomplete fiscal/catalog items, then marks them done when configured
        var checklistBefore = settings.GetSetupChecklist();
        Assert.Contains(checklistBefore.Items, i => i.Key == "business_profile" && i.Completed);
        Assert.Contains(checklistBefore.Items, i => i.Key == "tax_condition" && !i.Completed);

        settings.SetTaxCondition(TaxCondition.ResponsableInscripto, owner);
        storage.Products.Add(new Product { Id = storage.GetNextProductId(), Name = "Espresso", Price = 2500m, IsActive = true });
        var checklistAfter = settings.GetSetupChecklist();
        Assert.Contains(checklistAfter.Items, i => i.Key == "tax_condition" && i.Completed);
        Assert.Contains(checklistAfter.Items, i => i.Key == "products" && i.Completed);
    }

    [Fact]
    public async Task LegacyJsonAndPostgresMigration_RoundTripOperationalSettingsAndProductOptions()
    {
        // Legacy JSON without Operational field loads with all 6 payment methods enabled by default
        var legacyFile = Path.Combine(Path.GetTempPath(), $"gastro-legacy-op-{Guid.NewGuid():N}.json");
        var legacy = new DataStorageService(legacyFile);
        var json = JsonSerializer.Serialize(new
        {
            Products = legacy.Products,
            Users = legacy.Users,
            BusinessSettings = new { TaxCondition = TaxCondition.Monotributista }
        });
        await File.WriteAllTextAsync(legacyFile, json);

        var reloadedLegacy = DataStorageService.LoadLegacyReadOnly(legacyFile);
        Assert.Equal(TaxCondition.Monotributista, reloadedLegacy.BusinessSettings.TaxCondition);
        Assert.Equal(6, reloadedLegacy.BusinessSettings.Operational.EnabledPaymentMethods.Count);

        // SQLite migrated PostgresWorkspaceBridge roundtrip
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var _ = connection;
        var factory = new SqliteDbContextFactory(connection);

        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        var tenants = new TenantService(factory);
        var users = new TenantUserService(factory);
        var biz = await tenants.CreateBusinessAsync("tienda", "Tienda Café", TaxCondition.ResponsableInscripto);
        var branch = (await tenants.GetBranchesAsync(biz.Id)).Single();
        var owner = await users.EnsureDefaultOwnerAsync(biz.Id);

        var bridge = new PostgresWorkspaceBridge(factory);
        var storage1 = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(storage1, biz.Id, branch.Id);

        var settingsSvc = new BusinessSettingsService(storage1, new RecipeService(storage1, new InvoiceService(storage1)));
        var op = new BusinessOperationalSettings
        {
            CommercialName = "Tienda Café Palermo",
            EnableCounter = true,
            EnablePickupDelivery = true,
            EnabledPaymentMethods = [PaymentMethod.Cash, PaymentMethod.Transfer],
            RequireSupervisorPinForDiscounts = true,
            MaxCashierDiscountPercent = 5m,
            DefaultOpeningCash = 10000m
        };
        settingsSvc.UpdateOperationalSettings(op, owner);

        var prodSvc = new ProductService(storage1);
        var prod = new Product
        {
            Name = "Flat White",
            Price = 3200m,
            IsActive = true,
            OptionGroups =
            [
                new ProductOptionGroup
                {
                    Name = "Tamaño",
                    IsRequired = true,
                    AllowMultiple = false,
                    Options =
                    [
                        new ProductOptionItem { Name = "Chico", PriceDelta = 0m, IsActive = true },
                        new ProductOptionItem { Name = "Grande", PriceDelta = 600m, IsActive = true }
                    ]
                }
            ]
        };
        prodSvc.Add(prod);

        var storage2 = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(storage2, biz.Id, branch.Id);

        Assert.Equal("Tienda Café Palermo", storage2.BusinessSettings.Operational.CommercialName);
        Assert.True(storage2.BusinessSettings.Operational.RequireSupervisorPinForDiscounts);
        Assert.Equal([PaymentMethod.Cash, PaymentMethod.Transfer], storage2.BusinessSettings.Operational.EnabledPaymentMethods);

        var reloadedProd = storage2.Products.Single(p => p.Name == "Flat White");
        var group = Assert.Single(reloadedProd.OptionGroups);
        Assert.Equal("Tamaño", group.Name);
        Assert.Equal(2, group.Options.Count);
        Assert.Equal(600m, group.Options.Single(o => o.Name == "Grande").PriceDelta);
    }

    [Fact]
    public void ProductOptions_ValidatePricing_ReserveSiblingVariantStock_AndPersistInCartAndHistory()
    {
        var (storage, _, owner, _) = CreateStack();
        var products = new ProductService(storage);
        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        var recipes = new RecipeService(storage, invoices);
        var sales = new SaleService(storage);
        sales.SetRecipeService(recipes);
        sales.SetIngredientService(ingredients);
        new CashRegisterService(storage, sales).Open(100m);
        var history = new SaleHistoryService(storage);

        var cafe = new Ingredient { Name = "Café molido", Unit = "gr" };
        ingredients.Add(cafe, owner);
        ingredients.AdjustStock(cafe.Id, 100m, "Inicial", owner);

        var recipe = new Recipe
        {
            Name = "Latte",
            Yield = 1,
            Ingredients = [new RecipeIngredient { IngredientId = cafe.Id, IngredientName = cafe.Name, Quantity = 20m, Unit = "gr" }]
        };
        recipes.Add(recipe);

        var sizeGroup = new ProductOptionGroup
        {
            Name = "Tamaño",
            IsRequired = true,
            AllowMultiple = false,
            Options =
            [
                new ProductOptionItem { Name = "Normal", PriceDelta = 0m, IsActive = true },
                new ProductOptionItem { Name = "Doble", PriceDelta = 800m, IsActive = true }
            ]
        };
        var extraGroup = new ProductOptionGroup
        {
            Name = "Agregados",
            IsRequired = false,
            AllowMultiple = true,
            MaxSelections = 1,
            Options =
            [
                new ProductOptionItem { Name = "Vainilla", PriceDelta = 300m, IsActive = true },
                new ProductOptionItem { Name = "Caramelo", PriceDelta = 300m, IsActive = true }
            ]
        };

        // Invalid option group (negative resulting price) rejected
        Assert.Throws<InvalidOperationException>(() => products.Add(new Product
        {
            Name = "Malo",
            Price = 500m,
            OptionGroups = [new ProductOptionGroup { Name = "Desc", Options = [new ProductOptionItem { Name = "X", PriceDelta = -600m }] }]
        }));

        var latte = new Product
        {
            Name = "Latte",
            Price = 2000m,
            RecipeId = recipe.Id,
            IsActive = true,
            OptionGroups = [sizeGroup, extraGroup]
        };
        products.Add(latte);

        // Required selection missing rejected; exceeding MaxSelections rejected; valid selection priced accurately
        Assert.Throws<InvalidOperationException>(() => ProductOptionRules.ValidateAndPriceSelection(latte, []));
        Assert.Throws<InvalidOperationException>(() => ProductOptionRules.ValidateAndPriceSelection(latte,
        [
            (latte.OptionGroups[0], [latte.OptionGroups[0].Options[0]]),
            (latte.OptionGroups[1], [latte.OptionGroups[1].Options[0], latte.OptionGroups[1].Options[1]])
        ]));

        var (unitPrice, summary) = ProductOptionRules.ValidateAndPriceSelection(latte,
        [
            (latte.OptionGroups[0], [latte.OptionGroups[0].Options[1]]),
            (latte.OptionGroups[1], [latte.OptionGroups[1].Options[0]])
        ]);
        Assert.Equal(3100m, unitPrice);
        Assert.Contains("Tamaño: Doble", summary);
        Assert.Contains("Agregados: Vainilla", summary);

        // Stock is 100 gr (5 Lattes max total). Line1 has 2 "Normal", Line2 has 1 "Doble" -> Line2 max is 3 (5 - 2).
        var line1 = new SaleItem { ProductId = latte.Id, ProductName = latte.Name, Price = 2000m, Quantity = 2, SelectedOptionsSummary = "Tamaño: Normal" };
        var line2 = new SaleItem { ProductId = latte.Id, ProductName = latte.Name, Price = unitPrice, Quantity = 1, SelectedOptionsSummary = summary };
        var cart = new List<SaleItem> { line1, line2 };
        Assert.Equal(3, sales.GetMaxQuantity(cart, line2));

        // InMemoryPosCartStore roundtrip preserves SelectedOptionsSummary
        var cartStore = new InMemoryPosCartStore(storage);
        var sale = new Sale
        {
            Items = [line1, line2],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 7100m, ReceivedAmount = 7100m }]
        };
        var opId = Guid.NewGuid();
        cartStore.SaveActiveCart(owner, sale, opId);
        var restored = cartStore.GetActiveCart(owner);
        Assert.NotNull(restored);
        Assert.Equal(summary, restored!.Cart.Items[1].SelectedOptionsSummary);

        // Checkout and SaleHistory preserve SelectedOptionsSummary
        sales.Add(sale, owner);
        var detail = history.GetDetail(sale.Id, owner);
        Assert.NotNull(detail);
        Assert.Equal(summary, detail!.Lines[1].SelectedOptionsSummary);
    }

    [Fact]
    public async Task ProductsPage_CatchesInvalidOptionGroups_AndOperationFingerprintIncludesSelectedOptions()
    {
        var (storage, _, _, _) = CreateStack();
        var userService = new UserService(storage);
        var products = new ProductService(storage);
        var categories = new ProductCategoryService(storage);
        var auth = new AuthService(userService);
        Assert.True(auth.Login("owner", "Clave123!"));

        var page = new Products();
        var nav = new TestNavigation();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        typeof(Products).GetProperty("ProductService", flags)!.SetValue(page, products);
        typeof(Products).GetProperty("CategoryService", flags)!.SetValue(page, categories);
        typeof(Products).GetProperty("AuthService", flags)!.SetValue(page, auth);
        typeof(Products).GetProperty("Navigation", flags)!.SetValue(page, nav);

        var invalidProduct = new Product
        {
            Name = "Burger",
            Price = 5000m,
            IsActive = true,
            OptionGroups =
            [
                new ProductOptionGroup
                {
                    Name = "",
                    Options = [new ProductOptionItem { Name = "Simple", PriceDelta = 0m, IsActive = true }]
                }
            ]
        };
        typeof(Products).GetField("editingProduct", flags)!.SetValue(page, invalidProduct);

        var saveTask = (Task)typeof(Products).GetMethod("SaveProduct", flags)!.Invoke(page, null)!;
        await saveTask;

        var formError = (string?)typeof(Products).GetField("formError", flags)!.GetValue(page);
        Assert.False(string.IsNullOrWhiteSpace(formError));
        Assert.Empty(storage.Products);

        var fp1 = OperationFingerprint.ForSaleCheckout(new Sale
        {
            Items = [new SaleItem { ProductId = 1, ProductName = "Café", Price = 1000m, Quantity = 1, SelectedOptionsSummary = "Tamaño: Normal" }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 1000m, ReceivedAmount = 1000m }]
        });
        var fp2 = OperationFingerprint.ForSaleCheckout(new Sale
        {
            Items = [new SaleItem { ProductId = 1, ProductName = "Café", Price = 1000m, Quantity = 1, SelectedOptionsSummary = "Tamaño: Doble" }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 1000m, ReceivedAmount = 1000m }]
        });
        Assert.NotEqual(fp1, fp2);
    }
}
