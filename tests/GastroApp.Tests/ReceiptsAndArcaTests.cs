using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Pages;
using GastroApp.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GastroApp.Tests;

public class ReceiptsAndArcaTests
{
    private sealed class MockHttpHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = default!;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Responder(request));
    }

    private sealed class StubAccess : IArcaAccess
    {
        public Task<ArcaTicket> GetTicketAsync(ArcaEnvironment environment, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ArcaTicket("tok", "sig", DateTime.UtcNow.AddHours(1)));
        public string? ProviderCuit(ArcaEnvironment environment) => null;
    }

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

    private static (DataStorageService Storage, BusinessSettingsService Settings, User Owner) CreateStack()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"gastro-d1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var tempFile = Path.Combine(tempDir, "data.json");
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

    private sealed class StubArcaClient : IArcaClient
    {
        public Func<ArcaAuthorizationRequest, ArcaAuthorizationOutcome>? Handler { get; set; }
        public int Calls { get; private set; }

        public Task<ArcaAuthorizationOutcome> AuthorizeAsync(ArcaAuthorizationRequest request, Action<long>? sending = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Handler != null
                ? Handler(request)
                : ArcaAuthorizationOutcome.Deferred("ARCA deshabilitado."));
        }
    }

    [Fact]
    public void T2_ReceiptDocumentFormatter_And_ArcaProtocol_EncodeSafelyAndComputeFiscalData()
    {
        var sale = new Sale
        {
            Id = 12,
            Date = new DateTime(2026, 12, 1, 14, 30, 0),
            CreatedByUsername = "cajero1",
            Items =
            [
                new SaleItem
                {
                    ProductId = 1,
                    ProductName = "Pizza <Especial>",
                    SelectedOptionsSummary = "Tamaño: Grande (+$ 500)",
                    Notes = "Sin orégano",
                    Price = 10000m,
                    Quantity = 1
                }
            ],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 10000m, ReceivedAmount = 12000m }]
        };
        var op = new BusinessOperationalSettings
        {
            CommercialName = "La <Pizzería>",
            Address = "Av. Mayo 100",
            Phone = "11-4444-5555",
            PaperWidth = PrinterPaperWidth.Thermal58mm,
            ReceiptFooterNote = "¡Gracias <siempre>!"
        };
        var fiscal = new FiscalDocument
        {
            DocumentKind = FiscalDocumentKind.Invoice,
            VoucherType = FiscalVoucherType.FacturaB,
            PointOfSale = 2,
            VoucherNumber = 45,
            Status = FiscalDocumentStatus.Authorized,
            NetAmount = 8264.46m,
            VatAmount = 1735.54m,
            TotalAmount = 10000m,
            Cae = "74123456789012",
            CaeExpiresAt = new DateTime(2026, 12, 11),
            ArcaQrUrl = "https://www.arca.gob.ar/fe/qr/?p=test&x=1"
        };

        var originalText = ReceiptDocumentFormatter.FormatSaleTicketText(sale, op, fiscal, isCopy: false, printNumber: 1);
        Assert.Contains("ORIGINAL", originalText);
        Assert.Contains("CAE: 74123456789012", originalText);
        Assert.Contains("Pizza <Especial>", originalText);
        Assert.Contains("Tamaño: Grande", originalText);

        var copyHtml = ReceiptDocumentFormatter.FormatPrintableHtml("Ticket #12", originalText, PrinterPaperWidth.Thermal58mm, isCopy: true, printNumber: 2, fiscal);
        Assert.Contains("COPIA", copyHtml);
        Assert.Contains("58mm", copyHtml);
        Assert.DoesNotContain("<Especial>", copyHtml);
        Assert.DoesNotContain("<Pizzería>", copyHtml);
        Assert.Contains("Pizza &lt;Especial&gt;", copyHtml);

        var waUrl = ReceiptDocumentFormatter.BuildWhatsAppShareUrl(originalText);
        Assert.StartsWith("https://wa.me/?text=", waUrl);

        // Voucher type resolution & VAT split
        Assert.Equal(FiscalVoucherType.FacturaA, ArcaProtocol.ResolveVoucherType(TaxCondition.ResponsableInscripto, FiscalDocumentKind.Invoice, new CustomerFiscalInfo(80, "30-11111111-5", "Cliente SA")));
        Assert.Equal(FiscalVoucherType.FacturaB, ArcaProtocol.ResolveVoucherType(TaxCondition.ResponsableInscripto, FiscalDocumentKind.Invoice, new CustomerFiscalInfo(99, "0", "Consumidor Final")));
        Assert.Equal(FiscalVoucherType.NotaCreditoA, ArcaProtocol.ResolveVoucherType(TaxCondition.ResponsableInscripto, FiscalDocumentKind.CreditNote, new CustomerFiscalInfo(80, "30111111115", "Cliente SA")));
        Assert.Equal(FiscalVoucherType.FacturaC, ArcaProtocol.ResolveVoucherType(TaxCondition.Monotributista, FiscalDocumentKind.Invoice, new CustomerFiscalInfo(80, "30111111115", "Cliente SA")));

        var (netB, vatB) = ArcaProtocol.ComputeAmounts(1210m, FiscalVoucherType.FacturaB);
        Assert.Equal(1000m, netB);
        Assert.Equal(210m, vatB);

        var (netC, vatC) = ArcaProtocol.ComputeAmounts(1210m, FiscalVoucherType.FacturaC);
        Assert.Equal(1210m, netC);
        Assert.Equal(0m, vatC);

        var qrUrl = ArcaProtocol.BuildArcaQrUrl("20111111112", 2, FiscalVoucherType.FacturaB, 45, new DateTime(2026, 12, 1), 10000m, 99, "0", "74123456789012");
        Assert.StartsWith("https://www.arca.gob.ar/fe/qr/?p=", qrUrl);

        var soapLast = "<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body><FECompUltimoAutorizadoResponse xmlns=\"http://ar.gov.afip.dif.FEV1/\"><FECompUltimoAutorizadoResult><CbteNro>44</CbteNro></FECompUltimoAutorizadoResult></FECompUltimoAutorizadoResponse></soap:Body></soap:Envelope>";
        Assert.Equal(44L, ArcaProtocol.ParseFeCompUltimoAutorizadoResponse(soapLast));

        var soapOk = "<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body><FECAESolicitarResponse xmlns=\"http://ar.gov.afip.dif.FEV1/\"><FECAESolicitarResult><FeCabResp><Resultado>A</Resultado></FeCabResp><FeDetResp><FECAEDetResponse><Resultado>A</Resultado><CbteDesde>45</CbteDesde><CAE>74999999999999</CAE><CAEFchVto>20261211</CAEFchVto></FECAEDetResponse></FeDetResp></FECAESolicitarResult></FECAESolicitarResponse></soap:Body></soap:Envelope>";
        var parsedOk = ArcaProtocol.ParseFeCaeSolicitarResponse(soapOk);
        Assert.True(parsedOk.IsAuthorized);
        Assert.Equal("74999999999999", parsedOk.Cae);
        Assert.Equal(45L, parsedOk.VoucherNumber);
    }

    [Fact]
    public async Task T2_FiscalDocumentService_TracksCopies_QueuesDeferredWithoutBlockingSale_RetriesAndPreventsDuplicates()
    {
        var (storage, settings, owner) = CreateStack();
        var users = new UserService(storage);
        users.Add(new User { Username = "cashier", PasswordHash = "Clave123!", Role = UserRole.Cashier });
        var cashier = storage.Users.Single(u => u.Username == "cashier");

        settings.SetTaxCondition(TaxCondition.Monotributista, owner);
        settings.UpdateOperationalSettings(new BusinessOperationalSettings
        {
            CommercialName = "Bar Norte",
            ArcaEmitterCuit = "20-11111111-2",
            ArcaPointOfSale = 3
        }, owner);

        storage.Products.Add(new Product { Id = 1, Name = "Espresso", Price = 2500m, IsActive = true });
        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        var recipes = new RecipeService(storage, invoices);
        var saleService = new SaleService(storage);
        saleService.SetRecipeService(recipes);
        saleService.SetIngredientService(ingredients);
        new CashRegisterService(storage, saleService).Open(500m);

        var sale = new Sale
        {
            Items = [new SaleItem { ProductId = 1, ProductName = "Espresso", Price = 2500m, Quantity = 2 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 5000m, ReceivedAmount = 5000m }]
        };
        saleService.Add(sale, cashier);

        var stubClient = new StubArcaClient();
        var fiscalService = new FiscalDocumentService(storage, stubClient);

        // Print tracking: 1st = ORIGINAL, 2nd = COPIA
        var p1 = fiscalService.RecordSaleReceiptPrint(sale.Id, cashier);
        Assert.Equal(1, p1.PrintNumber);
        Assert.False(p1.IsCopy);

        var p2 = fiscalService.RecordSaleReceiptPrint(sale.Id, cashier);
        Assert.Equal(2, p2.PrintNumber);
        Assert.True(p2.IsCopy);
        Assert.Equal(2, sale.ReceiptPrintCount);

        // Offline/disabled ARCA defers cleanly without changing sale payments or total
        var pending = await fiscalService.QueueOrEmitForSaleAsync(sale.Id, null, cashier, emitNow: true);
        Assert.Equal(FiscalDocumentStatus.Pending, pending.Status);
        Assert.Equal(1, pending.AttemptsCount);
        Assert.Single(sale.Payments);
        Assert.Equal(5000m, sale.Total);

        // Retry when ARCA comes back authorizes pending document and blocks duplicate emission
        stubClient.Handler = req => ArcaAuthorizationOutcome.Authorized(
            voucherNumber: 101,
            cae: "74000000000101",
            caeExpiresAt: new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc),
            qrUrl: "https://www.arca.gob.ar/fe/qr/?p=ok");
        var authorizedCount = await fiscalService.RetryPendingDocumentsAsync(owner);
        Assert.Equal(1, authorizedCount);
        Assert.Equal(FiscalDocumentStatus.Authorized, pending.Status);
        Assert.Equal(101L, pending.VoucherNumber);
        Assert.Equal("74000000000101", pending.Cae);

        var callsBeforeDup = stubClient.Calls;
        var reEmit = await fiscalService.QueueOrEmitForSaleAsync(sale.Id, null, cashier, emitNow: true);
        Assert.Equal(pending.Id, reEmit.Id);
        Assert.Equal(callsBeforeDup, stubClient.Calls); // Anti-duplicate guarantee!

        // Partial refund cannot have credit note issued by Cashier, Owner succeeds cleanly
        var refund = saleService.Refund(
            sale.Id,
            "Café frío",
            [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Disposition = RefundDisposition.Waste }],
            [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 2500m }],
            owner);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            fiscalService.QueueOrEmitCreditNoteAsync(sale.Id, refund.Id, cashier));

        var creditNote = await fiscalService.QueueOrEmitCreditNoteAsync(sale.Id, refund.Id, owner);
        Assert.Equal(FiscalDocumentKind.CreditNote, creditNote.DocumentKind);
        Assert.Equal(FiscalVoucherType.NotaCreditoC, creditNote.VoucherType);
        Assert.Equal(2500m, creditNote.TotalAmount);
        Assert.Equal(FiscalDocumentStatus.Authorized, creditNote.Status);
    }

    [Fact]
    public async Task T3_ArcaHttpClientModes_And_FiscalSettingsPageDegradeSafely()
    {
        // Default disabled mode defers without outbound HTTP
        var disabledClient = new ArcaHttpClient(
            new HttpClient(),
            Options.Create(new ArcaOptions { Enabled = false, UseSimulatedHomologation = false }),
            NullLogger<ArcaHttpClient>.Instance, new StubAccess());
        var req = new ArcaAuthorizationRequest(
            "20111111112", 1, FiscalVoucherType.FacturaC, ArcaEnvironment.Homologation,
            DateTime.UtcNow, 99, "0", 1000m, 0m, 1000m);
        var deferred = await disabledClient.AuthorizeAsync(req);
        Assert.Equal(ArcaAuthorizationResultKind.Deferred, deferred.Kind);

        // Simulated homologation issues a 14-digit CAE and valid QR URL
        var simClient = new ArcaHttpClient(
            new HttpClient(),
            Options.Create(new ArcaOptions { Enabled = false, UseSimulatedHomologation = true }),
            NullLogger<ArcaHttpClient>.Instance, new StubAccess());
        var authorized = await simClient.AuthorizeAsync(req);
        Assert.Equal(ArcaAuthorizationResultKind.Authorized, authorized.Kind);
        Assert.Equal(14, authorized.Cae!.Length);
        Assert.StartsWith("https://www.arca.gob.ar/fe/qr/?p=", authorized.ArcaQrUrl);

        // FiscalSettings page loads cleanly both without and with FiscalDocumentService
        var (storage, settings, owner) = CreateStack();
        var auth = new AuthService(new UserService(storage));
        Assert.True(auth.Login("owner", "Clave123!"));

        var page = new FiscalSettings();
        var nav = new TestNavigation();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        typeof(FiscalSettings).GetProperty("BusinessSettingsService", flags)!.SetValue(page, settings);
        typeof(FiscalSettings).GetProperty("AuthService", flags)!.SetValue(page, auth);
        typeof(FiscalSettings).GetProperty("Navigation", flags)!.SetValue(page, nav);
        typeof(FiscalSettings).GetMethod("OnInitialized", flags)!.Invoke(page, null);
        Assert.Null(nav.Destination);

        typeof(FiscalSettings).GetProperty("FiscalService", flags)!.SetValue(page, new FiscalDocumentService(storage, simClient));
        typeof(FiscalSettings).GetMethod("OnInitialized", flags)!.Invoke(page, null);
        Assert.Null(nav.Destination);
    }

    private static string Soap(string operation, string result) =>
        $"<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body><{operation}Response xmlns=\"http://ar.gov.afip.dif.FEV1/\"><{operation}Result>{result}</{operation}Result></{operation}Response></soap:Body></soap:Envelope>";

    [Fact]
    public async Task AnInvoiceWhoseAnswerWasLost_IsRecovered_NotIssuedTwice()
    {
        var (storage, settings, owner) = CreateStack();
        settings.SetTaxCondition(TaxCondition.ResponsableInscripto, owner);
        settings.UpdateOperationalSettings(new BusinessOperationalSettings { CommercialName = "Bar", ArcaEmitterCuit = "20-11111111-2", ArcaPointOfSale = 2 }, owner);
        var sales = new SaleService(storage);
        sales.SetRecipeService(new RecipeService(storage, new InvoiceService(storage)));
        new CashRegisterService(storage, sales).Open(500m);
        storage.Products.Add(new Product { Id = 1, Name = "Milanesa", Price = 1210m, IsActive = true });
        Sale Sell()
        {
            var sale = new Sale { Items = [new SaleItem { ProductId = 1, ProductName = "Milanesa", Price = 1210m, Quantity = 1 }], Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 1210m, ReceivedAmount = 1210m }] };
            sales.Add(sale, owner);
            return sale;
        }

        // What ARCA has: the number and total of every voucher it authorized.
        var issued = new Dictionary<long, string>();
        var (answer, sessionExpired, calls) = (false, false, new List<string>());
        var handler = new MockHttpHandler
        {
            Responder = message =>
            {
                var body = message.Content!.ReadAsStringAsync().Result;
                var operation = message.Headers.GetValues("SOAPAction").Single().Split('/').Last().Trim('"');
                string Field(string name) => System.Xml.Linq.XDocument.Parse(body).Descendants().First(e => e.Name.LocalName == name).Value;
                calls.Add(operation);
                if (sessionExpired) return Xml(Soap(operation, "<CbteNro>0</CbteNro><Errors><Err><Code>600</Code><Msg>Token vencido</Msg></Err></Errors>"));
                switch (operation)
                {
                    case "FECompUltimoAutorizado":
                        return Xml(Soap(operation, $"<CbteNro>{issued.Keys.DefaultIfEmpty(40).Max()}</CbteNro>"));
                    case "FECompConsultar":
                        var number = long.Parse(Field("CbteNro"));
                        return Xml(Soap(operation, issued.TryGetValue(number, out var total)
                            ? $"<ResultGet><DocTipo>99</DocTipo><DocNro>0</DocNro><CbteFch>20261229</CbteFch><ImpTotal>{total}</ImpTotal><Resultado>A</Resultado><CodAutorizacion>7600000000{number:D4}</CodAutorizacion><FchVto>20270108</FchVto></ResultGet>"
                            : "<Errors><Err><Code>602</Code><Msg>No existen datos</Msg></Err></Errors>"));
                    default:
                        Assert.Equal("5", Field("CondicionIVAReceptorId"));
                        var next = long.Parse(Field("CbteDesde"));
                        issued.Add(next, Field("ImpTotal"));
                        return answer
                            ? Xml(Soap(operation, $"<FeDetResp><FECAEDetResponse><Resultado>A</Resultado><CbteDesde>{next}</CbteDesde><CAE>7600000000{next:D4}</CAE><CAEFchVto>20270108</CAEFchVto></FECAEDetResponse></FeDetResp>"))
                            : throw new HttpRequestException("se cortó");
                }
            }
        };
        static HttpResponseMessage Xml(string xml) => new(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "text/xml") };
        var fiscal = new FiscalDocumentService(storage, new ArcaHttpClient(new HttpClient(handler),
            Options.Create(new ArcaOptions { Enabled = true }), NullLogger<ArcaHttpClient>.Instance, new StubAccess()));

        var first = await fiscal.QueueOrEmitForSaleAsync(Sell().Id, null, owner);
        Assert.Equal((FiscalDocumentStatus.Pending, 41L), (first.Status, first.SentVoucherNumber));
        // Another sale of the same amount goes on with the next number.
        answer = true;
        var second = await fiscal.QueueOrEmitForSaleAsync(Sell().Id, null, owner);
        Assert.Equal((FiscalDocumentStatus.Authorized, 42L), (second.Status, second.VoucherNumber));

        // An expired session answers number 0 with an error: nothing is sent, and the document is not rejected.
        sessionExpired = true;
        Assert.Equal(0, await fiscal.RetryPendingDocumentsAsync(owner));
        Assert.Equal((FiscalDocumentStatus.Pending, 41L), (first.Status, first.SentVoucherNumber));
        Assert.Contains("Token vencido", first.ErrorMessage);

        sessionExpired = false;
        calls.Clear();
        Assert.Equal(1, await fiscal.RetryPendingDocumentsAsync(owner));
        Assert.Equal(["FECompUltimoAutorizado", "FECompConsultar"], calls);
        Assert.Equal((41L, "76000000000041", null, new DateOnly(2026, 12, 29)), (first.VoucherNumber, first.Cae, first.SentVoucherNumber, first.IssuedOn!.Value));
        Assert.Equal(2, issued.Count);

        // A number that another document has was never ours, so it takes a new one.
        var third = await fiscal.QueueOrEmitForSaleAsync(Sell().Id, null, owner, emitNow: false);
        third.SentVoucherNumber = 42;
        await fiscal.RetryPendingDocumentsAsync(owner);
        Assert.Equal(43L, third.VoucherNumber);

        // A cancelled sale is not invoiced afterwards, but what ARCA already authorized is still found.
        var (cancelled, sentAndCancelled) = (Sell(), Sell());
        var waiting = await fiscal.QueueOrEmitForSaleAsync(cancelled.Id, null, owner, emitNow: false);
        answer = false;
        var lost = await fiscal.QueueOrEmitForSaleAsync(sentAndCancelled.Id, null, owner);
        answer = true;
        sales.Cancel(cancelled.Id, "Error de carga", owner);
        sales.Cancel(sentAndCancelled.Id, "Error de carga", owner);
        await fiscal.RetryPendingDocumentsAsync(owner);
        Assert.Equal((FiscalDocumentStatus.Rejected, FiscalDocumentStatus.Authorized, 44L), (waiting.Status, lost.Status, lost.VoucherNumber));
        Assert.Equal(4, issued.Count);
    }

    [Fact]
    public void AnInvoiceStoredBeforeTheCondition_KeepsItsCreditNoteOfTypeA()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("gastro-legacy").FullName, "data.json");
        File.WriteAllText(file, """{"FiscalDocuments":[{"Id":1,"SaleId":1,"CustomerDocType":80,"CustomerDocNumber":"30111111118"},{"Id":2,"SaleId":2}]}""");
        Assert.Equal([CustomerVatCondition.ResponsableInscripto, CustomerVatCondition.ConsumidorFinal],
            new DataStorageService(file).FiscalDocuments.Select(d => d.CustomerVatCondition));
    }

    [Fact]
    public void TheVoucher_DependsOnTheIvaConditionOfTheCustomer()
    {
        FiscalVoucherType For(CustomerVatCondition? condition) =>
            ArcaProtocol.ResolveVoucherType(TaxCondition.ResponsableInscripto, FiscalDocumentKind.Invoice, new CustomerFiscalInfo(80, "30111111115", "Cliente", condition));
        Assert.Equal((FiscalVoucherType.FacturaA, FiscalVoucherType.FacturaA, FiscalVoucherType.FacturaB, FiscalVoucherType.FacturaA),
            (For(CustomerVatCondition.ResponsableInscripto), For(CustomerVatCondition.Monotributo), For(CustomerVatCondition.Exento), For(null)));
    }

    [Fact]
    public async Task T5_Hardening_NullActorRejected_JsonResetClearsFiscalDocs_SoapRejectionAndMockHttp_AndCancellationCreditNote()
    {
        var (storage, settings, owner) = CreateStack();
        settings.SetTaxCondition(TaxCondition.ResponsableInscripto, owner);
        settings.UpdateOperationalSettings(new BusinessOperationalSettings
        {
            CommercialName = "Resto Centro",
            ArcaEmitterCuit = "20-11111111-2",
            ArcaPointOfSale = 2
        }, owner);

        storage.Products.Add(new Product { Id = 1, Name = "Milanesa", Price = 1210m, IsActive = true });
        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        var recipes = new RecipeService(storage, invoices);
        var saleService = new SaleService(storage);
        saleService.SetRecipeService(recipes);
        saleService.SetIngredientService(ingredients);
        new CashRegisterService(storage, saleService).Open(500m);

        var sale = new Sale
        {
            Items = [new SaleItem { ProductId = 1, ProductName = "Milanesa", Price = 1210m, Quantity = 1 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 1210m, ReceivedAmount = 1210m }]
        };
        saleService.Add(sale, owner);

        // Mock HttpMessageHandler for enabled ARCA SOAP roundtrip, rejection, and malformed XML
        var handler = new MockHttpHandler();
        var enabledClient = new ArcaHttpClient(
            new HttpClient(handler),
            Options.Create(new ArcaOptions { Enabled = true }),
            NullLogger<ArcaHttpClient>.Instance, new StubAccess());

        handler.Responder = req =>
        {
            var soapAction = req.Headers.GetValues("SOAPAction").FirstOrDefault() ?? string.Empty;
            var xml = soapAction.Contains("FECompUltimoAutorizado")
                ? "<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body><FECompUltimoAutorizadoResponse xmlns=\"http://ar.gov.afip.dif.FEV1/\"><FECompUltimoAutorizadoResult><CbteNro>9</CbteNro></FECompUltimoAutorizadoResult></FECompUltimoAutorizadoResponse></soap:Body></soap:Envelope>"
                : "<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body><FECAESolicitarResponse xmlns=\"http://ar.gov.afip.dif.FEV1/\"><FECAESolicitarResult><FeCabResp><Resultado>A</Resultado></FeCabResp><FeDetResp><FECAEDetResponse><Resultado>A</Resultado><CbteDesde>10</CbteDesde><CAE>75000000000010</CAE><CAEFchVto>20261220</CAEFchVto></FECAEDetResponse></FeDetResp></FECAESolicitarResult></FECAESolicitarResponse></soap:Body></soap:Envelope>";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "text/xml") };
        };

        var fiscalService = new FiscalDocumentService(storage, enabledClient);

        // P1 #2: Null actor fails closed with UnauthorizedAccessException across FiscalDocumentService
        Assert.Throws<UnauthorizedAccessException>(() => fiscalService.RecordSaleReceiptPrint(sale.Id, null));
        Assert.Throws<UnauthorizedAccessException>(() => fiscalService.GetPendingDocuments(null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fiscalService.QueueOrEmitForSaleAsync(sale.Id, null, null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fiscalService.QueueOrEmitCreditNoteAsync(sale.Id, null, null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fiscalService.RetryPendingDocumentsAsync(null));

        // Authorize invoice via mocked HTTP SOAP exchange
        var inv = await fiscalService.QueueOrEmitForSaleAsync(sale.Id, null, owner);
        Assert.Equal(FiscalDocumentStatus.Authorized, inv.Status);
        Assert.Equal(10L, inv.VoucherNumber);
        Assert.Equal("75000000000010", inv.Cae);

        // Cancellation + Credit Note (saleRefundId: null) + anti-duplicate guard
        saleService.Cancel(sale.Id, "Error de carga", owner);
        var cancelText = ReceiptDocumentFormatter.FormatCancellationReceiptText(sale, settings.OperationalSettings, null);
        Assert.Contains("COMPROBANTE DE ANULACIÓN", cancelText);
        Assert.Contains("Error de carga", cancelText);

        var nc1 = await fiscalService.QueueOrEmitCreditNoteAsync(sale.Id, null, owner);
        Assert.Equal(FiscalDocumentKind.CreditNote, nc1.DocumentKind);
        Assert.Equal(FiscalVoucherType.NotaCreditoB, nc1.VoucherType);
        Assert.Equal(FiscalDocumentStatus.Authorized, nc1.Status);
        var nc2 = await fiscalService.QueueOrEmitCreditNoteAsync(sale.Id, null, owner);
        Assert.Equal(nc1.Id, nc2.Id);

        // Refund receipt formatting
        var refundSample = new SaleRefund
        {
            Id = 5,
            Reason = "Sobrante",
            Total = 605m,
            Lines = [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Amount = 605m, Disposition = RefundDisposition.Waste }],
            Payments = [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 605m }]
        };
        var refundText = ReceiptDocumentFormatter.FormatRefundReceiptText(sale, refundSample, settings.OperationalSettings, nc1);
        Assert.Contains("COMPROBANTE DE DEVOLUCIÓN #5", refundText);
        Assert.Contains("Nota de Crédito B", refundText);

        // SOAP "R" rejection and malformed XML -> Deferred
        var rejXml = "<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body><FECAESolicitarResponse xmlns=\"http://ar.gov.afip.dif.FEV1/\"><FECAESolicitarResult><FeCabResp><Resultado>R</Resultado></FeCabResp><FeDetResp><FECAEDetResponse><Resultado>R</Resultado><Observaciones><Obs><Msg>Fecha fuera de rango</Msg></Obs></Observaciones></FECAEDetResponse></FeDetResp></FECAESolicitarResult></FECAESolicitarResponse></soap:Body></soap:Envelope>";
        var parsedRej = ArcaProtocol.ParseFeCaeSolicitarResponse(rejXml);
        Assert.False(parsedRej.IsAuthorized);
        Assert.Contains("Fecha fuera de rango", parsedRej.ErrorMessage);

        Assert.Contains("<service>wsfe</service>", ArcaProtocol.BuildWsaaLoginTicketRequestXml(DateTime.UtcNow));

        handler.Responder = req =>
        {
            var soapAction = req.Headers.GetValues("SOAPAction").FirstOrDefault() ?? string.Empty;
            var xml = soapAction.Contains("FECompUltimoAutorizado")
                ? "<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body><FECompUltimoAutorizadoResponse xmlns=\"http://ar.gov.afip.dif.FEV1/\"><FECompUltimoAutorizadoResult><CbteNro>9</CbteNro></FECompUltimoAutorizadoResult></FECompUltimoAutorizadoResponse></soap:Body></soap:Envelope>"
                : rejXml;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "text/xml") };
        };
        var rejectedOutcome = await enabledClient.AuthorizeAsync(new ArcaAuthorizationRequest(
            "20111111112", 2, FiscalVoucherType.FacturaB, ArcaEnvironment.Homologation,
            DateTime.UtcNow, 99, "0", 1000m, 210m, 1210m));
        Assert.Equal(ArcaAuthorizationResultKind.Rejected, rejectedOutcome.Kind);

        handler.Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not-xml", Encoding.UTF8, "text/xml") };
        var malformedOutcome = await enabledClient.AuthorizeAsync(new ArcaAuthorizationRequest(
            "20111111112", 2, FiscalVoucherType.FacturaB, ArcaEnvironment.Homologation,
            DateTime.UtcNow, 99, "0", 1000m, 210m, 1210m));
        Assert.Equal(ArcaAuthorizationResultKind.Deferred, malformedOutcome.Kind);

        // P1 #1: JSON ResetAll clears in-memory and persisted FiscalDocuments
        Assert.NotEmpty(storage.FiscalDocuments);
        storage.ResetAll(owner);
        Assert.Empty(storage.FiscalDocuments);
    }
}
