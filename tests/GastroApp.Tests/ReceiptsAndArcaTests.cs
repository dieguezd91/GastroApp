using System.Text.Json;
using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class ReceiptsAndArcaTests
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

    private static (DataStorageService Storage, BusinessSettingsService Settings, User Owner) CreateStack()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"gastro-d1-{Guid.NewGuid():N}.json");
        var storage = new DataStorageService(tempFile);
        storage.Users.Clear();
        storage.Products.Clear();
        storage.Sales.Clear();
        storage.SaleRefunds.Clear();
        storage.CashRegisters.Clear();
        storage.CashMovements.Clear();

        var users = new UserService(storage);
        users.Add(new User { Username = "owner", PasswordHash = "Clave123!", Role = UserRole.Owner });
        var owner = storage.Users.Single(u => u.Username == "owner");
        var settings = new BusinessSettingsService(storage, new RecipeService(storage, new InvoiceService(storage)));
        return (storage, settings, owner);
    }

    [Fact]
    public async Task T1_OperationalPrintAndArcaSettings_Validate_AndPersistThroughJsonAndPostgresBridge()
    {
        var (storage, settings, owner) = CreateStack();

        // Invalid ARCA CUIT rejected
        Assert.Throws<InvalidOperationException>(() => settings.UpdateOperationalSettings(new BusinessOperationalSettings
        {
            ArcaEmitterCuit = "20-12345678-0"
        }, owner));

        // Invalid ARCA point of sale rejected
        Assert.Throws<InvalidOperationException>(() => settings.UpdateOperationalSettings(new BusinessOperationalSettings
        {
            ArcaPointOfSale = 0
        }, owner));

        // Footer note too long rejected
        Assert.Throws<InvalidOperationException>(() => settings.UpdateOperationalSettings(new BusinessOperationalSettings
        {
            ReceiptFooterNote = new string('A', 241)
        }, owner));

        // Valid print & ARCA settings normalize CUIT cleanly
        settings.UpdateOperationalSettings(new BusinessOperationalSettings
        {
            CommercialName = "Bodegón Sur",
            PaperWidth = PrinterPaperWidth.Thermal58mm,
            ReceiptFooterNote = "Gracias por su compra",
            ArcaEmitterCuit = "20-11111111-2",
            ArcaPointOfSale = 4,
            ArcaEnvironment = ArcaEnvironment.Production,
            ArcaAutoQueueOnSale = true
        }, owner);

        Assert.Equal("20111111112", storage.BusinessSettings.Operational.ArcaEmitterCuit);
        Assert.Equal(PrinterPaperWidth.Thermal58mm, storage.BusinessSettings.Operational.PaperWidth);
        Assert.Equal(4, storage.BusinessSettings.Operational.ArcaPointOfSale);
        Assert.True(storage.BusinessSettings.Operational.ArcaAutoQueueOnSale);

        // Legacy JSON missing FiscalDocuments and Operational.PaperWidth loads with safe defaults
        var legacyJson = JsonSerializer.Serialize(new
        {
            Products = Array.Empty<object>(),
            Users = new[] { owner }
        });
        var legacyPath = Path.Combine(Path.GetTempPath(), $"gastro-d1-legacy-{Guid.NewGuid():N}.json");
        File.WriteAllText(legacyPath, legacyJson);
        var legacyStorage = new DataStorageService(legacyPath);
        Assert.Empty(legacyStorage.FiscalDocuments);
        Assert.Equal(PrinterPaperWidth.Thermal80mm, legacyStorage.BusinessSettings.Operational.PaperWidth);
        Assert.Equal(1, legacyStorage.BusinessSettings.Operational.ArcaPointOfSale);

        // SQLite relational migration + PostgresWorkspaceBridge roundtrip for FiscalDocuments & Sale print count
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new SqliteDbContextFactory(connection);
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        var tenants = new TenantService(factory);
        var tenantUsers = new TenantUserService(factory);
        var biz = await tenants.CreateBusinessAsync("bodegon-sur", "Bodegón Sur");
        var dbOwner = await tenantUsers.EnsureDefaultOwnerAsync(biz.Id);
        var branch = (await tenants.GetBranchesAsync(biz.Id)).First();
        var bridge = new PostgresWorkspaceBridge(factory);

        var pgStorage = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(pgStorage, biz.Id, branch.Id);
        var opSale = new Sale
        {
            Id = 50,
            CreatedByUserId = dbOwner.Id,
            CreatedByUsername = dbOwner.Username,
            Items = [new SaleItem { ProductId = 1, ProductName = "Milanesa", Price = 8000m, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 8000m, ReceivedAmount = 8000m }],
            ReceiptPrintCount = 2,
            LastReceiptPrintedAtUtc = DateTime.UtcNow,
            LastReceiptPrintedByUsername = dbOwner.Username
        };
        pgStorage.Sales.Add(opSale);
        pgStorage.FiscalDocuments.Add(new FiscalDocument
        {
            Id = 77,
            SaleId = 50,
            DocumentKind = FiscalDocumentKind.Invoice,
            VoucherType = FiscalVoucherType.FacturaB,
            PointOfSale = 4,
            VoucherNumber = 12,
            Status = FiscalDocumentStatus.Authorized,
            CustomerDocType = 99,
            CustomerDocNumber = "0",
            CustomerName = "Consumidor Final",
            NetAmount = 6611.57m,
            VatAmount = 1388.43m,
            TotalAmount = 8000m,
            Cae = "74123456789012",
            CaeExpiresAt = new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc),
            ArcaQrUrl = "https://www.arca.gob.ar/fe/qr/?p=eyJ2ZXIiOjF9",
            RequestedByUserId = dbOwner.Id,
            RequestedByUsername = dbOwner.Username
        });

        bridge.SyncSnapshot(pgStorage, biz.Id, branch.Id);

        var reloaded = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(reloaded, biz.Id, branch.Id);

        var loadedSale = Assert.Single(reloaded.Sales);
        Assert.Equal(2, loadedSale.ReceiptPrintCount);
        Assert.Equal(dbOwner.Username, loadedSale.LastReceiptPrintedByUsername);

        var loadedDoc = Assert.Single(reloaded.FiscalDocuments);
        Assert.Equal(77, loadedDoc.Id);
        Assert.Equal(FiscalVoucherType.FacturaB, loadedDoc.VoucherType);
        Assert.Equal("74123456789012", loadedDoc.Cae);
    }
}
