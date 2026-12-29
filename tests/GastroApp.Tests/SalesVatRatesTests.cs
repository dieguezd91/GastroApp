using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using GastroApp.Shared.Pos;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GastroApp.Tests;

// The fuzz loops and full SQLite migrations here are CPU-heavy; running them alone keeps wall-clock
// sensitive tests (e.g. Capa1HardeningRegressionTests' 5-second deadlock guard) from timing out.
[CollectionDefinition(nameof(SalesVatRatesTests), DisableParallelization = true)]
public sealed class SalesVatRatesSerialCollection;

// Spec: odd/tasks/sales-vat-rates.md (S1-S5).
[Collection(nameof(SalesVatRatesTests))]
public class SalesVatRatesTests
{
    private const string BLegendTitle = "Régimen de Transparencia Fiscal al Consumidor (Ley 27.743)";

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

    private sealed class RecordingArcaClient : IArcaClient
    {
        public List<ArcaAuthorizationRequest> Requests { get; } = new();
        private long _next = 1;

        public Task<ArcaAuthorizationOutcome> AuthorizeAsync(ArcaAuthorizationRequest request, Action<long>? sending = null, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(ArcaAuthorizationOutcome.Authorized(_next++, "74000000000001", DateTime.UtcNow.AddDays(10), "https://www.arca.gob.ar/fe/qr/?p=ok"));
        }
    }

    private sealed record Stack(
        DataStorageService Storage,
        SaleService Sales,
        ProductService Products,
        FiscalDocumentService Fiscal,
        RecordingArcaClient Arca,
        User Owner);

    private static Stack CreateStack(TaxCondition condition)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"gastro-vat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var storage = new DataStorageService(Path.Combine(tempDir, "data.json"));
        storage.Users.Clear();
        storage.Products.Clear();
        storage.Sales.Clear();
        storage.SaleRefunds.Clear();
        storage.CashRegisters.Clear();
        storage.CashMovements.Clear();

        new UserService(storage).Add(new User { Username = "owner", PasswordHash = "Clave123!", Role = UserRole.Owner });
        var owner = storage.Users.Single(u => u.Username == "owner");

        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        var recipes = new RecipeService(storage, invoices);
        var settings = new BusinessSettingsService(storage, recipes);
        settings.SetTaxCondition(condition, owner);
        settings.UpdateOperationalSettings(new BusinessOperationalSettings
        {
            CommercialName = "Panadería Sur",
            ArcaEmitterCuit = "20-11111111-2",
            ArcaPointOfSale = 3
        }, owner);

        var saleService = new SaleService(storage);
        saleService.SetRecipeService(recipes);
        saleService.SetIngredientService(ingredients);
        new CashRegisterService(storage, saleService).Open(1000m);

        var arca = new RecordingArcaClient();
        return new Stack(storage, saleService, new ProductService(storage), new FiscalDocumentService(storage, arca), arca, owner);
    }

    private static Sale Sell(Stack stack, params (int ProductId, string Name, decimal Price, int Quantity)[] lines)
    {
        var sale = new Sale
        {
            Items = lines.Select(l => new SaleItem { ProductId = l.ProductId, ProductName = l.Name, Price = l.Price, Quantity = l.Quantity }).ToList()
        };
        sale.Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = sale.Total, ReceivedAmount = sale.Total }];
        stack.Sales.Add(sale, stack.Owner);
        return sale;
    }

    // ---- S1 ----

    [Fact]
    public void S1_Product_DefaultsTo21_AcceptsListedRates_AndRejectsOthers()
    {
        var stack = CreateStack(TaxCondition.ResponsableInscripto);

        var defaulted = new Product { Name = "Gaseosa", Price = 1210m };
        stack.Products.Add(defaulted);
        Assert.Equal(21m, stack.Storage.Products.Single(p => p.Id == defaulted.Id).VatRate);

        var bread = new Product { Name = "Pan francés", Price = 1000m, VatRate = 10.5m };
        stack.Products.Add(bread);
        Assert.Equal(10.5m, bread.VatRate);

        Assert.Throws<InvalidOperationException>(() => stack.Products.Add(new Product { Name = "Raro", Price = 100m, VatRate = 7m }));

        // Update keeps validating and persists the new rate.
        Assert.Throws<InvalidOperationException>(() => stack.Products.Update(new Product { Id = bread.Id, Name = "Pan francés", Price = 1000m, VatRate = 19m }));
        stack.Products.Update(new Product { Id = defaulted.Id, Name = "Gaseosa", Price = 1210m, VatRate = 27m });
        Assert.Equal(27m, stack.Storage.Products.Single(p => p.Id == defaulted.Id).VatRate);
    }

    // ---- S2 ----

    [Fact]
    public void S2_Checkout_SnapshotsProductRate_AndIgnoresLaterProductEdits()
    {
        var stack = CreateStack(TaxCondition.ResponsableInscripto);
        stack.Storage.Products.Add(new Product { Id = 1, Name = "Pan francés", Price = 1000m, VatRate = 10.5m, IsActive = true });

        // A caller-provided rate is never trusted: checkout owns the snapshot.
        var sale = new Sale { Items = [new SaleItem { ProductId = 1, ProductName = "Pan francés", Price = 1000m, Quantity = 1, VatRate = 27m }] };
        sale.Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 1000m, ReceivedAmount = 1000m }];
        stack.Sales.Add(sale, stack.Owner);

        Assert.Equal(10.5m, sale.Items[0].VatRate);

        stack.Storage.Products[0].VatRate = 21m;
        Assert.Equal(10.5m, sale.Items[0].VatRate);
    }

    [Fact]
    public void S2_JsonFallback_RoundTripsProductAndSaleLineRates()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gastro-vat-json-{Guid.NewGuid():N}.json");
        var storage = new DataStorageService(path);
        storage.Products.Clear();
        storage.Sales.Clear();
        storage.Products.Add(new Product { Id = 1, Name = "Pan", Price = 1000m, VatRate = 10.5m });
        storage.Sales.Add(new Sale { Id = 1, Items = [new SaleItem { ProductId = 1, ProductName = "Pan", Price = 1000m, Quantity = 1, VatRate = 10.5m }] });
        storage.SaveToFile();

        var reloaded = new DataStorageService(path);
        Assert.Equal(10.5m, reloaded.Products.Single().VatRate);
        Assert.Equal(10.5m, reloaded.Sales.Single().Items.Single().VatRate);
    }

    // ---- S2 + S5 ----

    [Fact]
    public async Task S5_Migration_AndPostgresBridge_RoundTripRates_WithLegacyLinesNull()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new SqliteDbContextFactory(connection);
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        var tenants = new TenantService(factory);
        var tenantUsers = new TenantUserService(factory);
        var biz = await tenants.CreateBusinessAsync("panaderia-sur", "Panadería Sur");
        var dbOwner = await tenantUsers.EnsureDefaultOwnerAsync(biz.Id);
        var branch = (await tenants.GetBranchesAsync(biz.Id)).First();
        var bridge = new PostgresWorkspaceBridge(factory);

        var pg = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(pg, biz.Id, branch.Id);
        var breadId = pg.GetNextProductId();
        pg.Products.Add(new Product { Id = breadId, Name = "Pan", Price = 1000m, VatRate = 10.5m });
        var sodaId = pg.GetNextProductId();
        pg.Products.Add(new Product { Id = sodaId, Name = "Gaseosa", Price = 1210m });
        pg.Sales.Add(new Sale
        {
            Id = 9,
            CreatedByUserId = dbOwner.Id,
            CreatedByUsername = dbOwner.Username,
            Items =
            [
                new SaleItem { ProductId = breadId, ProductName = "Pan", Price = 1000m, Quantity = 1, VatRate = 10.5m },
                new SaleItem { ProductId = sodaId, ProductName = "Gaseosa", Price = 1210m, Quantity = 1 }
            ],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 2210m, ReceivedAmount = 2210m }]
        });
        bridge.SyncSnapshot(pg, biz.Id, branch.Id);

        var reloaded = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(reloaded, biz.Id, branch.Id);
        Assert.Equal(10.5m, reloaded.Products.Single(p => p.Id == breadId).VatRate);
        Assert.Equal(21m, reloaded.Products.Single(p => p.Id == sodaId).VatRate);
        var items = reloaded.Sales.Single(s => s.Id == 9).Items.OrderBy(i => i.LineIndex).ToList();
        Assert.Equal(10.5m, items[0].VatRate);
        Assert.Null(items[1].VatRate);
        Assert.Equal(21m, items[1].EffectiveVatRate);
    }

    [Fact]
    public async Task S1_S5_ZeroRateProduct_SurvivesPostgresInsertAndUpdate()
    {
        // Regression: a model-level database default made EF store 0 % as 21 %.
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new SqliteDbContextFactory(connection);
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }
        var tenants = new TenantService(factory);
        var biz = await tenants.CreateBusinessAsync("almacen-exento", "Almacén Exento");
        var branch = (await tenants.GetBranchesAsync(biz.Id)).First();
        var bridge = new PostgresWorkspaceBridge(factory);

        var pg = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(pg, biz.Id, branch.Id);
        var exemptId = pg.GetNextProductId();
        pg.Products.Add(new Product { Id = exemptId, Name = "Exento", Price = 100m, VatRate = 0m });
        var editedId = pg.GetNextProductId();
        pg.Products.Add(new Product { Id = editedId, Name = "Dos y medio", Price = 100m, VatRate = 2.5m });
        bridge.SyncSnapshot(pg, biz.Id, branch.Id);

        var reloaded = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(reloaded, biz.Id, branch.Id);
        Assert.Equal(0m, reloaded.Products.Single(p => p.Id == exemptId).VatRate);

        reloaded.Products.Single(p => p.Id == editedId).VatRate = 0m;
        bridge.SyncSnapshot(reloaded, biz.Id, branch.Id);
        var again = DataStorageService.CreatePostgresBacked();
        await bridge.InitializeWorkspaceAsync(again, biz.Id, branch.Id);
        Assert.Equal(0m, again.Products.Single(p => p.Id == editedId).VatRate);
    }

    [Fact]
    public async Task S5_Migration_BackfillsExistingProductsWith21()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new SqliteDbContextFactory(connection);
        await using (var db = await factory.CreateDbContextAsync())
        {
            var migrator = db.GetService<IMigrator>();
            var migrations = db.Database.GetMigrations().ToList();
            var previous = migrations[migrations.FindIndex(m => m.EndsWith("_AddSalesVatRates", StringComparison.Ordinal)) - 1];
            await migrator.MigrateAsync(previous);
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF");
            await db.Database.ExecuteSqlRawAsync("INSERT INTO Products (Id, BusinessId, Name, Price, Cost, IsActive) VALUES (501, 1, 'legacy', 10, 0, 1)");
            await migrator.MigrateAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT VatRate FROM Products WHERE Id = 501";
        var rate = Convert.ToDecimal(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(21m, rate);
    }

    [Fact]
    public void S1_VatRateKey_MatchesFormOptions_ForDatabaseScaledValues()
    {
        // PostgreSQL numeric(5,2) comes back as 21.00 / 10.50; the product form must still select the option.
        var options = FiscalRules.VatRates.Select(FiscalRules.VatRateKey).ToList();
        Assert.Contains(FiscalRules.VatRateKey(21.00m), options);
        Assert.Contains(FiscalRules.VatRateKey(10.50m), options);
        Assert.Contains(FiscalRules.VatRateKey(0.00m), options);
        Assert.Equal("10.5", FiscalRules.VatRateKey(10.50m));
    }

    // ---- S3 ----

    [Fact]
    public void S3_Breakdown_RoundingNeverExceedsTotal_DeterministicCase()
    {
        // Regression: giving the remainder to the last (highest) rate overshot the total by one cent.
        var lines = ArcaProtocol.ComputeVatBreakdown(
            [(5m, 4060.59m), (10.5m, 19445.14m), (10.5m, 11800.57m), (27m, 1.16m), (5m, 26.52m), (0m, 18185.61m)],
            35.98m, FiscalVoucherType.FacturaA);

        Assert.Equal(35.98m, lines.Sum(l => l.Net + l.Vat));
        Assert.All(lines, l => Assert.True(l.Net >= 0m && l.Vat >= 0m));
    }

    [Fact]
    public void S3_Breakdown_AlwaysAddsUpToTotal_WithNonNegativeLines_Fuzz()
    {
        var random = new Random(12345);
        var rates = FiscalRules.VatRates.ToArray();
        for (var iteration = 0; iteration < 20_000; iteration++)
        {
            var parts = Enumerable.Range(0, random.Next(1, 7))
                .Select(_ => (Rate: rates[random.Next(rates.Length)], Gross: Math.Round((decimal)random.NextDouble() * 20000m, 2)))
                .ToList();
            var gross = parts.Sum(p => p.Gross);
            var total = Math.Round(gross * (decimal)random.NextDouble(), 2);

            var lines = ArcaProtocol.ComputeVatBreakdown(parts, total, FiscalVoucherType.FacturaB);

            if (total == 0m)
            {
                Assert.Empty(lines);
                continue;
            }
            Assert.Equal(total, lines.Sum(l => l.Net + l.Vat));
            Assert.All(lines, l => Assert.True(l.Net >= 0m && l.Vat >= 0m));
        }
    }

    [Fact]
    public void S3_Breakdown_CentTotals_OverEveryRate_StillAddUp()
    {
        var random = new Random(7);
        for (var iteration = 0; iteration < 20_000; iteration++)
        {
            var parts = FiscalRules.VatRates.Select(r => (r, Math.Round((decimal)random.NextDouble() * 5m + 0.01m, 2))).ToList();
            var total = random.Next(1, 40) / 100m;

            var lines = ArcaProtocol.ComputeVatBreakdown(parts, total, FiscalVoucherType.FacturaB);

            Assert.Equal(total, lines.Sum(l => l.Net + l.Vat));
            Assert.All(lines, l => Assert.True(l.Net >= 0m && l.Vat >= 0m));
        }
    }

    [Fact]
    public void S3_Breakdown_SingleReducedRate()
    {
        var lines = ArcaProtocol.ComputeVatBreakdown([(10.5m, 1000m)], 1000m, FiscalVoucherType.FacturaB);

        var line = Assert.Single(lines);
        Assert.Equal(new FiscalVatLine(10.5m, 904.98m, 95.02m), line);
    }

    [Fact]
    public void S3_Breakdown_MixedRates_ProratesSaleDiscount_AndAddsUpToTotal()
    {
        // Pan $1.000 (10,5 %) + gaseosa $1.210 (21 %), 10 % discount on the whole sale: total $1.989.
        var lines = ArcaProtocol.ComputeVatBreakdown([(21m, 1210m), (10.5m, 1000m)], 1989m, FiscalVoucherType.FacturaA);

        Assert.Equal(
            [new FiscalVatLine(10.5m, 814.48m, 85.52m), new FiscalVatLine(21m, 900m, 189m)],
            lines);
        Assert.Equal(1989m, lines.Sum(l => l.Net + l.Vat));
    }

    [Fact]
    public void S3_Breakdown_FacturaC_HasNoVat_AndLegacyComputeAmountsStillWorks()
    {
        Assert.Empty(ArcaProtocol.ComputeVatBreakdown([(10.5m, 1000m)], 1000m, FiscalVoucherType.FacturaC));
        Assert.Empty(ArcaProtocol.ComputeVatBreakdown([(21m, 500m)], 500m, FiscalVoucherType.NotaCreditoC));

        // Existing behaviour kept for callers that only have a total.
        Assert.Equal((1000m, 210m), ArcaProtocol.ComputeAmounts(1210m, FiscalVoucherType.FacturaB));
        Assert.Equal((1210m, 0m), ArcaProtocol.ComputeAmounts(1210m, FiscalVoucherType.FacturaC));
    }

    [Fact]
    public void S3_SoapEnvelope_SendsOneAlicIvaPerRate()
    {
        var request = new ArcaAuthorizationRequest(
            "20111111112", 3, FiscalVoucherType.FacturaA, ArcaEnvironment.Homologation, new DateTime(2026, 12, 3),
            80, "30111111115", 1714.48m, 274.52m, 1989m,
            VatLines: [new FiscalVatLine(10.5m, 814.48m, 85.52m), new FiscalVatLine(21m, 900m, 189m)]);

        var xml = ArcaProtocol.BuildFeCaeSolicitarEnvelope(request, "token", "sign", 10);

        Assert.Contains("<fe:ImpNeto>1714.48</fe:ImpNeto>", xml);
        Assert.Contains("<fe:ImpIVA>274.52</fe:ImpIVA>", xml);
        Assert.Contains("<fe:Id>4</fe:Id>", xml);
        Assert.Contains("<fe:BaseImp>814.48</fe:BaseImp>", xml);
        Assert.Contains("<fe:Importe>85.52</fe:Importe>", xml);
        Assert.Contains("<fe:Id>5</fe:Id>", xml);
        Assert.Contains("<fe:BaseImp>900.00</fe:BaseImp>", xml);
        Assert.Contains("<fe:Importe>189.00</fe:Importe>", xml);
    }

    [Fact]
    public async Task S3_FiscalService_IssuesInvoiceAndPartialRefundCreditNote_PerRate()
    {
        var stack = CreateStack(TaxCondition.ResponsableInscripto);
        stack.Storage.Products.Add(new Product { Id = 1, Name = "Pan", Price = 1000m, VatRate = 10.5m, IsActive = true });
        stack.Storage.Products.Add(new Product { Id = 2, Name = "Gaseosa", Price = 1210m, VatRate = 21m, IsActive = true });
        var sale = Sell(stack, (1, "Pan", 1000m, 1), (2, "Gaseosa", 1210m, 1));

        var invoice = await stack.Fiscal.QueueOrEmitForSaleAsync(sale.Id, null, stack.Owner);

        Assert.Equal(FiscalVoucherType.FacturaB, invoice.VoucherType);
        Assert.Equal(904.98m + 1000m, invoice.NetAmount);
        Assert.Equal(95.02m + 210m, invoice.VatAmount);
        Assert.Equal(2210m, invoice.TotalAmount);
        var sent = Assert.Single(stack.Arca.Requests);
        Assert.Equal([new FiscalVatLine(10.5m, 904.98m, 95.02m), new FiscalVatLine(21m, 1000m, 210m)], sent.VatLines);

        // Refunding only the bread credits only 10,5 %.
        var refund = stack.Sales.Refund(
            sale.Id, "Pan duro",
            [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Disposition = RefundDisposition.Waste }],
            [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 1000m }],
            stack.Owner);
        var creditNote = await stack.Fiscal.QueueOrEmitCreditNoteAsync(sale.Id, refund.Id, stack.Owner);

        Assert.Equal(FiscalVoucherType.NotaCreditoB, creditNote.VoucherType);
        Assert.Equal(904.98m, creditNote.NetAmount);
        Assert.Equal(95.02m, creditNote.VatAmount);
        Assert.Equal([new FiscalVatLine(10.5m, 904.98m, 95.02m)], stack.Arca.Requests[^1].VatLines);
    }

    [Fact]
    public async Task S3_LegacySaleLineWithoutRate_IsInvoicedAt21()
    {
        var stack = CreateStack(TaxCondition.ResponsableInscripto);
        stack.Storage.Products.Add(new Product { Id = 1, Name = "Milanesa", Price = 1210m, IsActive = true });
        var sale = Sell(stack, (1, "Milanesa", 1210m, 1));
        sale.Items[0].VatRate = null; // stored before rates existed

        var invoice = await stack.Fiscal.QueueOrEmitForSaleAsync(sale.Id, null, stack.Owner);

        Assert.Equal(1000m, invoice.NetAmount);
        Assert.Equal(210m, invoice.VatAmount);
    }

    [Fact]
    public async Task S3_Monotributo_StillIssuesFacturaC_WithoutVat()
    {
        var stack = CreateStack(TaxCondition.Monotributista);
        stack.Storage.Products.Add(new Product { Id = 1, Name = "Pan", Price = 1000m, VatRate = 10.5m, IsActive = true });
        var sale = Sell(stack, (1, "Pan", 1000m, 1));

        var invoice = await stack.Fiscal.QueueOrEmitForSaleAsync(sale.Id, null, stack.Owner);

        Assert.Equal(FiscalVoucherType.FacturaC, invoice.VoucherType);
        Assert.Equal(1000m, invoice.NetAmount);
        Assert.Equal(0m, invoice.VatAmount);
        Assert.Empty(stack.Arca.Requests.Single().VatLines ?? []);
    }

    // ---- S4 ----

    [Fact]
    public async Task S4_FacturaB_PrintsTransparencyLegend_WithContainedVat_AndNoNetSplit()
    {
        var stack = CreateStack(TaxCondition.ResponsableInscripto);
        stack.Storage.Products.Add(new Product { Id = 1, Name = "Pan", Price = 1000m, VatRate = 10.5m, IsActive = true });
        var sale = Sell(stack, (1, "Pan", 1000m, 1));
        var invoice = await stack.Fiscal.QueueOrEmitForSaleAsync(sale.Id, null, stack.Owner);

        var text = ReceiptDocumentFormatter.FormatSaleTicketText(sale, stack.Storage.BusinessSettings.Operational, invoice, isCopy: false, printNumber: 1);

        Assert.Contains(BLegendTitle, text);
        Assert.Contains($"IVA Contenido: {PosFormat.Money(95.02m)}", text);
        Assert.DoesNotContain("Neto", text);
    }

    [Fact]
    public async Task S4_RefundCreditNoteB_PrintsLegend()
    {
        var stack = CreateStack(TaxCondition.ResponsableInscripto);
        stack.Storage.Products.Add(new Product { Id = 1, Name = "Pan", Price = 1000m, VatRate = 10.5m, IsActive = true });
        var sale = Sell(stack, (1, "Pan", 1000m, 2));
        await stack.Fiscal.QueueOrEmitForSaleAsync(sale.Id, null, stack.Owner);
        var refund = stack.Sales.Refund(
            sale.Id, "Devolución",
            [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Disposition = RefundDisposition.Waste }],
            [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 1000m }],
            stack.Owner);
        var creditNote = await stack.Fiscal.QueueOrEmitCreditNoteAsync(sale.Id, refund.Id, stack.Owner);

        var text = ReceiptDocumentFormatter.FormatRefundReceiptText(sale, refund, stack.Storage.BusinessSettings.Operational, creditNote);

        Assert.Contains(BLegendTitle, text);
        Assert.Contains($"IVA Contenido: {PosFormat.Money(95.02m)}", text);
    }

    [Fact]
    public async Task S4_FacturaA_PrintsNetAndVatPerRate_WithoutLegend()
    {
        var stack = CreateStack(TaxCondition.ResponsableInscripto);
        stack.Storage.Products.Add(new Product { Id = 1, Name = "Pan", Price = 1000m, VatRate = 10.5m, IsActive = true });
        stack.Storage.Products.Add(new Product { Id = 2, Name = "Gaseosa", Price = 1210m, VatRate = 21m, IsActive = true });
        var sale = Sell(stack, (1, "Pan", 1000m, 1), (2, "Gaseosa", 1210m, 1));
        var invoice = await stack.Fiscal.QueueOrEmitForSaleAsync(sale.Id, new CustomerFiscalInfo(80, "30-11111111-8", "Cliente SA"), stack.Owner);

        var text = ReceiptDocumentFormatter.FormatSaleTicketText(sale, stack.Storage.BusinessSettings.Operational, invoice, isCopy: false, printNumber: 1);

        Assert.Equal(FiscalVoucherType.FacturaA, invoice.VoucherType);
        Assert.Contains($"Neto gravado: {PosFormat.Money(1904.98m)}", text);
        Assert.Contains($"IVA 10,5 %: {PosFormat.Money(95.02m)}", text);
        Assert.Contains($"IVA 21 %: {PosFormat.Money(210m)}", text);
        Assert.DoesNotContain(BLegendTitle, text);
    }

    [Fact]
    public async Task S4_FacturaC_PrintsNoVatInformation()
    {
        var stack = CreateStack(TaxCondition.Monotributista);
        stack.Storage.Products.Add(new Product { Id = 1, Name = "Pan", Price = 1000m, VatRate = 10.5m, IsActive = true });
        var sale = Sell(stack, (1, "Pan", 1000m, 1));
        var invoice = await stack.Fiscal.QueueOrEmitForSaleAsync(sale.Id, null, stack.Owner);

        var text = ReceiptDocumentFormatter.FormatSaleTicketText(sale, stack.Storage.BusinessSettings.Operational, invoice, isCopy: false, printNumber: 1);

        Assert.DoesNotContain("IVA", text);
        Assert.DoesNotContain(BLegendTitle, text);
    }
}
