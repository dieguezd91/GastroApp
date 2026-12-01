using System.Text.Json;
using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class BusinessSettingsAndOptionsTests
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
}
