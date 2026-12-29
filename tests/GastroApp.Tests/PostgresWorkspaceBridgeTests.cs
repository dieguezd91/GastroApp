using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GastroApp.Tests;

public class PostgresWorkspaceBridgeTests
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
    public async Task PostgresBackedWorkspace_SeedsDatabase_PersistsOperationsWithoutDataJson_AndRehydratesAcrossRestarts()
    {
        var tempDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"gastro-bridge-{Guid.NewGuid():N}"));
        try
        {
            var dataJsonPath = Path.Combine(tempDir.FullName, "data.json");
            var (connection, factory) = await CreateMigratedFactoryAsync();
            await using var _ = connection;

            var tenants = new TenantService(factory);
            var users = new TenantUserService(factory);
            var biz = await tenants.CreateBusinessAsync("principal", "Casa central", cancellationToken: CancellationToken.None);
            var branch = (await tenants.GetBranchesAsync(biz.Id)).Single();
            await users.EnsureDefaultOwnerAsync(biz.Id);

            var bridge = new PostgresWorkspaceBridge(factory);
            var storage1 = DataStorageService.CreatePostgresBacked();
            await bridge.InitializeWorkspaceAsync(storage1, biz.Id, branch.Id, dataJsonPath);

            // Fresh workspace seeded into DB without creating data.json on disk.
            Assert.False(File.Exists(dataJsonPath));
            Assert.NotEmpty(storage1.Products);
            Assert.NotEmpty(storage1.Users);

            var owner = storage1.Users.Single(u => u.Username == "admin");
            var invoices = new InvoiceService(storage1);
            var ingredients = new IngredientService(storage1, invoices);
            invoices.SetIngredientService(ingredients);
            var recipes = new RecipeService(storage1, invoices);
            invoices.SetRecipeService(recipes);
            var products = new ProductService(storage1);
            var sales = new SaleService(storage1);
            sales.SetRecipeService(recipes);
            sales.SetIngredientService(ingredients);
            var cash = new CashRegisterService(storage1, sales);

            cash.Open(300m);
            var coffee = storage1.Products.First(p => p.Name == "Café");
            var opId = Guid.NewGuid();
            var offlineAt = new DateTime(2026, 11, 28, 9, 30, 0, DateTimeKind.Utc);
            var sale = new Sale
            {
                ClientOperationId = opId,
                RecordedOffline = true,
                ClientRecordedAt = offlineAt,
                Items = [new SaleItem { ProductId = coffee.Id, ProductName = coffee.Name, Price = coffee.Price, Quantity = 2 }],
                Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = coffee.Price * 2, ReceivedAmount = coffee.Price * 2 }]
            };
            sales.Add(sale, owner);
            Assert.False(File.Exists(dataJsonPath));

            // Simulate process restart with a fresh DataStorageService instance hydrated from DB.
            var storage2 = DataStorageService.CreatePostgresBacked();
            await bridge.InitializeWorkspaceAsync(storage2, biz.Id, branch.Id, dataJsonPath);

            Assert.False(File.Exists(dataJsonPath));
            Assert.NotNull(storage2.CurrentCashRegister);
            Assert.True(storage2.CurrentCashRegister!.IsOpen);
            var reloadedSale = Assert.Single(storage2.Sales);
            Assert.Equal(opId, reloadedSale.ClientOperationId);
            Assert.True(reloadedSale.RecordedOffline);
            Assert.Equal(new DateTime(2026, 11, 28, 6, 30, 0), reloadedSale.Date);
            Assert.Equal(offlineAt, BusinessClock.ToUtc(reloadedSale.ClientRecordedAt!.Value));
            Assert.NotNull(reloadedSale.Items[0].StockConsumption);
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PostgresWorkspaceBridge_ImportsLegacyDataJsonOnce_AndResetAllClearsDbWithoutWritingDiskFiles()
    {
        var tempDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"gastro-legacy-{Guid.NewGuid():N}"));
        try
        {
            var legacyPath = Path.Combine(tempDir.FullName, "data.json");
            var legacy = new DataStorageService(legacyPath);
            legacy.Products.Clear();
            legacy.Products.Add(new Product { Id = legacy.GetNextProductId(), Name = "Empanada Salteña", Price = 250m, IsActive = true });
            legacy.Sales.Add(new Sale
            {
                Id = legacy.GetNextSaleId(),
                Date = DateTime.UtcNow.AddDays(-2),
                IsStockConsumptionReliable = false,
                Items = [new SaleItem { ProductId = 1, ProductName = "Empanada Salteña", Price = 250m, Quantity = 1, StockConsumption = null }]
            });
            legacy.BusinessSettings.TaxCondition = TaxCondition.Monotributista;
            legacy.SaveToFile();
            var legacyBytes = await File.ReadAllBytesAsync(legacyPath);

            var (connection, factory) = await CreateMigratedFactoryAsync();
            await using var _ = connection;

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = "Host=localhost;Database=gastroapp_test;Username=postgres"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddSingleton<IDbContextFactory<GastroDbContext>>(factory);
            services.AddSingleton<TenantService>();
            services.AddSingleton<TenantUserService>();
            services.AddSingleton<PostgresWorkspaceBridge>();

            await using var provider = services.BuildServiceProvider();
            var pgStorage = DataStorageService.CreatePostgresBacked();
            var initialized = await DatabaseInitializer.InitializeIfConfiguredAsync(
                provider,
                config,
                NullLogger.Instance,
                pgStorage,
                legacyDataFilePath: legacyPath);

            Assert.True(initialized);
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath));
            Assert.Equal(TaxCondition.Monotributista, pgStorage.BusinessSettings.TaxCondition);
            Assert.Contains(pgStorage.Products, p => p.Name == "Empanada Salteña");
            var importedSale = Assert.Single(pgStorage.Sales);
            Assert.Null(importedSale.Items[0].StockConsumption);
            Assert.Equal(legacy.Sales[0].Date, BusinessClock.ToUtc(importedSale.Date), TimeSpan.FromMilliseconds(1));
            Assert.All(pgStorage.Invoices, inv => Assert.Equal(DateTimeKind.Utc, inv.Date.Kind));

            // Mutating and calling SaveToFile() updates DB without modifying legacyPath on disk.
            pgStorage.Products.Add(new Product { Id = pgStorage.GetNextProductId(), Name = "Nuevo Post Cutover", Price = 500m });
            pgStorage.SaveToFile();
            Assert.Equal(legacyBytes, await File.ReadAllBytesAsync(legacyPath));

            // ResetAll wipes operational data atomically in DB while preserving admin user and zero disk files.
            var admin = pgStorage.Users.Single(u => u.Username == "admin");
            var token = pgStorage.ResetAll(admin);
            Assert.NotEqual(string.Empty, token);
            Assert.Empty(pgStorage.Products);
            Assert.Empty(pgStorage.Sales);
            Assert.Single(pgStorage.Users);
            Assert.Empty(Directory.GetFiles(tempDir.FullName, "data.backup-*"));

            // Second restart hydrates the reset empty workspace.
            var pgRestart = DataStorageService.CreatePostgresBacked();
            var bridge = provider.GetRequiredService<PostgresWorkspaceBridge>();
            await bridge.InitializeWorkspaceAsync(pgRestart, 1, 1, legacyPath);
            Assert.Empty(pgRestart.Products);
            Assert.Empty(pgRestart.Sales);
        }
        finally
        {
            if (tempDir.Exists) tempDir.Delete(recursive: true);
        }
    }
}
