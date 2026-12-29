using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GastroApp.Tests;

public class PublicDemoModeTests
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

    private sealed class StubHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class ThrowingMercadoPagoClient : IMercadoPagoClient
    {
        public int CallCount { get; private set; }

        public Task<MercadoPagoPreapprovalResult> CreatePreapprovalAsync(
            MercadoPagoCreatePreapprovalRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            throw new InvalidOperationException("IMercadoPagoClient must never be called for demo business.");
        }

        public Task<MercadoPagoPreapprovalSnapshot?> GetPreapprovalAsync(
            string preapprovalId,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            throw new InvalidOperationException("IMercadoPagoClient must never be called for demo business.");
        }

        public Task<MercadoPagoAuthorizedPaymentSnapshot?> GetAuthorizedPaymentAsync(
            string authorizedPaymentId,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            throw new InvalidOperationException("IMercadoPagoClient must never be called for demo business.");
        }

        public Task CancelPreapprovalAsync(string preapprovalId, CancellationToken cancellationToken = default)
        {
            CallCount++;
            throw new InvalidOperationException("IMercadoPagoClient must never be called for demo business.");
        }
    }

    private sealed class ThrowingArcaClient : IArcaClient
    {
        public int CallCount { get; private set; }

        public Task<ArcaAuthorizationOutcome> AuthorizeAsync(
            ArcaAuthorizationRequest request,
            Action<long>? sending = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            throw new InvalidOperationException("IArcaClient must never be called for demo business.");
        }
    }

    private static async Task<(SqliteConnection Connection, SqliteDbContextFactory Factory)> CreateMigratedDatabaseAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new SqliteDbContextFactory(connection);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        return (connection, factory);
    }

    private static DemoModeService CreateEnabledDemoMode(
        string slug = "demo",
        string host = "demo.mandilapp.com",
        int cooldownSeconds = 15) =>
        new(new DemoOptions
        {
            Enabled = true,
            BusinessSlug = slug,
            Host = host,
            BusinessName = "Mandil Bistró (Demo)",
            ResetIntervalMinutes = 120,
            ManualResetCooldownSeconds = cooldownSeconds,
            ProductionAppUrl = "https://gastroapp-a0no.onrender.com"
        });

    private static DefaultHttpContext CreateCookieContext(string? rawToken, IServiceProvider? services = null)
    {
        var ctx = new DefaultHttpContext { RequestServices = services ?? new ServiceCollection().AddLogging().BuildServiceProvider() };
        if (!string.IsNullOrWhiteSpace(rawToken))
        {
            ctx.Request.Headers.Cookie = $"{AuthEndpoints.SessionCookieName}={rawToken}";
        }
        return ctx;
    }

    private static string ExtractCookieToken(DefaultHttpContext ctx)
    {
        var setCookie = ctx.Response.Headers.SetCookie.ToString();
        var firstPart = setCookie.Split(';')[0];
        return Uri.UnescapeDataString(firstPart[(AuthEndpoints.SessionCookieName.Length + 1)..]);
    }

    [Fact]
    public void DemoSeedBuilder_PopulatesCompleteProductionLikeDataset()
    {
        var snapshot = DataStorageService.CreatePostgresBacked();
        var baseUsers = new List<User>
        {
            new()
            {
                Id = 10,
                BusinessId = 2,
                DefaultBranchId = 2,
                Username = DemoOptions.DefaultOwnerUsername,
                NormalizedUsername = DemoOptions.DefaultOwnerUsername,
                DisplayName = "Dueño Demo",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("secret"),
                PinHash = BCrypt.Net.BCrypt.HashPassword(DemoOptions.DefaultOwnerPin),
                Role = UserRole.Owner,
                IsActive = true
            },
            new()
            {
                Id = 11,
                BusinessId = 2,
                DefaultBranchId = 2,
                Username = DemoOptions.DefaultCashierUsername,
                NormalizedUsername = DemoOptions.DefaultCashierUsername,
                DisplayName = "Cajero Demo",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("secret2"),
                PinHash = BCrypt.Net.BCrypt.HashPassword(DemoOptions.DefaultCashierPin),
                Role = UserRole.Employee,
                IsActive = true
            }
        };

        var now = new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);
        DemoSeedBuilder.Populate(snapshot, baseUsers, now);

        Assert.Equal(TaxCondition.ResponsableInscripto, snapshot.BusinessSettings.TaxCondition);
        Assert.True(FiscalRules.TryNormalizeCuit(snapshot.BusinessSettings.Operational.ArcaEmitterCuit, out _));
        Assert.Equal(4, snapshot.ProductCategories.Count);
        Assert.Equal(14, snapshot.Ingredients.Count);
        Assert.Contains(snapshot.Ingredients, i => i.CurrentStock > 0m && i.CurrentStock <= i.MinStock);
        Assert.Contains(snapshot.Ingredients, i => i.CurrentStock == 0m);
        Assert.Equal(3, snapshot.Suppliers.Count);
        Assert.All(snapshot.Suppliers, s => Assert.True(FiscalRules.TryNormalizeCuit(s.Cuit, out _)));
        Assert.Equal(3, snapshot.Invoices.Count);
        Assert.Contains(snapshot.Invoices, i => i.Type == InvoiceType.A);
        Assert.Contains(snapshot.Invoices, i => i.Type == InvoiceType.C);

        // Smart Purchasing shows price spike alerts between Invoice 1 and Invoice 2.
        var invSvc = new InvoiceService(snapshot);
        var purchasing = new PurchasingIntelligenceService(snapshot, new IngredientService(snapshot, invSvc), new RecipeService(snapshot, invSvc));
        Assert.NotEmpty(purchasing.GetPriceIncreaseAlerts(thresholdPercent: 10m));

        Assert.Equal(6, snapshot.Recipes.Count);
        Assert.Contains(snapshot.Recipes, r => r.SubRecipes.Count > 0 && r.WastePercent > 0m);
        Assert.Contains(snapshot.Recipes, r => r.CostIndicator == "red");

        Assert.Equal(10, snapshot.Products.Count);
        Assert.Contains(snapshot.Products, p => p.OptionGroups.Count >= 2);
        Assert.Contains(snapshot.Products, p => p.VatRate == 10.5m);
        Assert.Contains(snapshot.Products, p => p.VatRate == 21m);
        Assert.Contains(snapshot.Products, p => p.Cost is > 0m && p.Margin < 30m);

        Assert.Equal(2, snapshot.CashRegisters.Count);
        Assert.Single(snapshot.CashRegisters, r => !r.IsOpen);
        Assert.Single(snapshot.CashRegisters, r => r.IsOpen);
        Assert.Single(snapshot.CashCounts);
        Assert.Single(snapshot.Summaries);
        Assert.Single(snapshot.StockCounts);
        Assert.True(snapshot.Sales.Count >= 7);
        Assert.Contains(snapshot.Sales, s => s.Payments.Count > 1);
        Assert.Contains(snapshot.Sales, s => s.DiscountType == DiscountType.Percentage);
        Assert.Contains(snapshot.Sales, s => s.Items.Any(i => !string.IsNullOrEmpty(i.SelectedOptionsSummary)));
        Assert.Single(snapshot.SaleRefunds);
        Assert.Contains(snapshot.FiscalDocuments, d => d.Status == FiscalDocumentStatus.Authorized && !string.IsNullOrWhiteSpace(d.Cae));
        Assert.Contains(snapshot.FiscalDocuments, d => d.Status == FiscalDocumentStatus.Pending);
    }

    [Fact]
    public async Task DemoTenantService_EnsureAndReset_IsolatesRealTenantsAndPreservesBaseUsers()
    {
        var (connection, factory) = await CreateMigratedDatabaseAsync();
        await using var dbConnection = connection;

        var tenants = new TenantService(factory);
        var tenantUsers = new TenantUserService(factory);
        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);

        // Seed two real customer businesses ("principal" and "cafe-real") with custom data.
        var principalBiz = await tenants.EnsureDefaultBusinessAsync();
        var principalOwner = await tenantUsers.EnsureDefaultOwnerAsync(principalBiz.Id);
        var principalStorage = registry.GetOrLoadWorkspace(principalBiz.Id);
        var principalProducts = new ProductService(principalStorage);
        principalProducts.Add(new Product { Name = "Producto Real Principal", Price = 9999m });

        var realBiz = await tenants.CreateBusinessAsync("cafe-real", "Café Real", TaxCondition.Monotributista);
        var realOwner = await tenantUsers.EnsureDefaultOwnerAsync(realBiz.Id);
        var realStorage = registry.GetOrLoadWorkspace(realBiz.Id);
        var realProducts = new ProductService(realStorage);
        realProducts.Add(new Product { Name = "Torta Real", Price = 8500m });

        var demoMode = CreateEnabledDemoMode();
        var fakeUtcNow = new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);
        var demoService = new DemoTenantService(
            factory,
            demoMode,
            bridge,
            registry,
            NullLogger<DemoTenantService>.Instance,
            isPostgresConfigured: true,
            utcNowProvider: () => fakeUtcNow);

        await demoService.EnsureDemoReadyAsync();

        var demoOwner = await demoService.GetDemoUserAsync(DemoAccountRole.Owner);
        var demoCashier = await demoService.GetDemoUserAsync(DemoAccountRole.Employee);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var activeDemoSession = await sessionStore.IssueSessionForUserAsync(demoOwner, "Browser");
        Assert.NotNull(activeDemoSession);

        // Simulate visitor mutations inside the demo tenant (add a custom user + session + delete products).
        var visitor = await tenantUsers.CreateUserAsync(
            demoOwner.BusinessId,
            "visitante1",
            "Clave123!",
            UserRole.Cashier,
            actor: demoOwner);
        var visitorSession = await sessionStore.IssueSessionForUserAsync(visitor, "Visitor");
        Assert.NotNull(visitorSession);

        var demoWorkspace = registry.GetOrLoadWorkspace(demoOwner.BusinessId);
        var demoProdSvc = new ProductService(demoWorkspace);
        foreach (var prod in demoProdSvc.GetAll().ToList())
        {
            demoProdSvc.Delete(prod.Id);
        }
        Assert.Empty(demoProdSvc.GetAll());

        // Advance past cooldown and reset demo.
        fakeUtcNow = fakeUtcNow.AddMinutes(1);
        var resetResult = await demoService.ResetDemoAsync(enforceCooldown: true);
        Assert.True(resetResult.ResetPerformed);
        Assert.False(resetResult.CooldownActive);

        // Demo data restored cleanly, base user IDs & PasswordHashes preserved, visitor user/session removed.
        var reloadedDemoWorkspace = registry.GetOrLoadWorkspace(demoOwner.BusinessId);
        Assert.Equal(10, reloadedDemoWorkspace.Products.Count);
        Assert.Equal(2, reloadedDemoWorkspace.Users.Count);

        var demoOwnerAfter = await demoService.GetDemoUserAsync(DemoAccountRole.Owner);
        var demoCashierAfter = await demoService.GetDemoUserAsync(DemoAccountRole.Employee);
        Assert.Equal(demoOwner.Id, demoOwnerAfter.Id);
        Assert.Equal(demoOwner.PasswordHash, demoOwnerAfter.PasswordHash);
        Assert.Equal(demoCashier.Id, demoCashierAfter.Id);
        Assert.Equal(demoCashier.PasswordHash, demoCashierAfter.PasswordHash);

        // Active demo session stays valid after reset; visitor session is gone.
        Assert.NotNull(sessionStore.HydrateSessionContextFromRawToken(activeDemoSession!.RawToken, out _));
        Assert.Null(sessionStore.HydrateSessionContextFromRawToken(visitorSession!.RawToken, out _));

        // Real customer tenants remain completely untouched.
        registry.InvalidateTenant(principalBiz.Id);
        registry.InvalidateTenant(realBiz.Id);
        Assert.Contains(registry.GetOrLoadWorkspace(principalBiz.Id).Products, p => p.Name == "Producto Real Principal");
        Assert.Single(registry.GetOrLoadWorkspace(realBiz.Id).Products, p => p.Name == "Torta Real");
        Assert.NotNull(principalOwner);
        Assert.NotNull(realOwner);
    }

    [Fact]
    public async Task DemoTenantService_RefusesMisconfiguredPrincipalSlug()
    {
        var (connection, factory) = await CreateMigratedDatabaseAsync();
        await using var dbConnection = connection;

        var bridge = new PostgresWorkspaceBridge(factory);
        var demoMode = CreateEnabledDemoMode(slug: TenantService.DefaultBusinessSlug);
        Assert.False(demoMode.IsEnabled);

        var demoService = new DemoTenantService(
            factory,
            demoMode,
            bridge,
            workspaceRegistry: null,
            NullLogger<DemoTenantService>.Instance,
            isPostgresConfigured: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => demoService.EnsureDemoReadyAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => demoService.ResetDemoAsync(enforceCooldown: false));
    }

    [Fact]
    public async Task AuthEndpoints_DemoLogin_And_DemoReset_SecurityMatrix()
    {
        var (connection, factory) = await CreateMigratedDatabaseAsync();
        await using var dbConnection = connection;

        var tenants = new TenantService(factory);
        var tenantUsers = new TenantUserService(factory);
        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);

        var realBiz = await tenants.CreateBusinessAsync("real-shop", "Real Shop");
        var realOwner = await tenantUsers.EnsureDefaultOwnerAsync(realBiz.Id);
        var realSession = await sessionStore.IssueSessionForUserAsync(realOwner, "RealBrowser");
        Assert.NotNull(realSession);

        var fakeUtcNow = new DateTime(2026, 12, 9, 16, 0, 0, DateTimeKind.Utc);
        var disabledMode = new DemoModeService(new DemoOptions { Enabled = false, BusinessSlug = "demo" });
        var disabledTenantSvc = new DemoTenantService(
            factory, disabledMode, bridge, registry, NullLogger<DemoTenantService>.Instance, isPostgresConfigured: true, () => fakeUtcNow);

        // Missing CSRF -> 400
        var noCsrfCtx = CreateCookieContext(null);
        await (await AuthEndpoints.HandleDemoLoginAsync(noCsrfCtx, new DemoLoginRequest("owner"), disabledMode, disabledTenantSvc, sessionStore, CancellationToken.None))
            .ExecuteAsync(noCsrfCtx);
        Assert.Equal(StatusCodes.Status400BadRequest, noCsrfCtx.Response.StatusCode);

        // Disabled -> 404 on both login and reset
        var disabledLoginCtx = CreateCookieContext(null);
        disabledLoginCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        await (await AuthEndpoints.HandleDemoLoginAsync(disabledLoginCtx, new DemoLoginRequest("owner"), disabledMode, disabledTenantSvc, sessionStore, CancellationToken.None))
            .ExecuteAsync(disabledLoginCtx);
        Assert.Equal(StatusCodes.Status404NotFound, disabledLoginCtx.Response.StatusCode);

        var disabledResetCtx = CreateCookieContext(null);
        disabledResetCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        await (await AuthEndpoints.HandleDemoResetAsync(disabledResetCtx, disabledMode, disabledTenantSvc, sessionStore, CancellationToken.None))
            .ExecuteAsync(disabledResetCtx);
        Assert.Equal(StatusCodes.Status404NotFound, disabledResetCtx.Response.StatusCode);

        // Enabled -> owner & employee login succeed and issue HttpOnly cookie
        var enabledMode = CreateEnabledDemoMode(cooldownSeconds: 30);
        var enabledTenantSvc = new DemoTenantService(
            factory, enabledMode, bridge, registry, NullLogger<DemoTenantService>.Instance, isPostgresConfigured: true, () => fakeUtcNow);

        var empCtx = CreateCookieContext(null);
        empCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        await (await AuthEndpoints.HandleDemoLoginAsync(empCtx, new DemoLoginRequest("employee"), enabledMode, enabledTenantSvc, sessionStore, CancellationToken.None))
            .ExecuteAsync(empCtx);
        Assert.Equal(StatusCodes.Status200OK, empCtx.Response.StatusCode);
        var empToken = ExtractCookieToken(empCtx);
        var empHydrated = sessionStore.HydrateSessionContextFromRawToken(empToken, out _);
        Assert.NotNull(empHydrated);
        Assert.Equal(DemoOptions.DefaultCashierUsername, empHydrated!.User.Username);
        Assert.Equal(UserRole.Employee, empHydrated.User.Role);
        Assert.Equal("demo", empHydrated.Business!.Slug);

        var ownerCtx = CreateCookieContext(null);
        ownerCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        await (await AuthEndpoints.HandleDemoLoginAsync(ownerCtx, new DemoLoginRequest("owner"), enabledMode, enabledTenantSvc, sessionStore, CancellationToken.None))
            .ExecuteAsync(ownerCtx);
        Assert.Equal(StatusCodes.Status200OK, ownerCtx.Response.StatusCode);
        var ownerToken = ExtractCookieToken(ownerCtx);

        // Anonymous reset -> 401
        var anonResetCtx = CreateCookieContext(null);
        anonResetCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        await (await AuthEndpoints.HandleDemoResetAsync(anonResetCtx, enabledMode, enabledTenantSvc, sessionStore, CancellationToken.None))
            .ExecuteAsync(anonResetCtx);
        Assert.Equal(StatusCodes.Status401Unauthorized, anonResetCtx.Response.StatusCode);

        // Real tenant session calling reset -> 403 Forbidden
        var realResetCtx = CreateCookieContext(realSession!.RawToken);
        realResetCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        await (await AuthEndpoints.HandleDemoResetAsync(realResetCtx, enabledMode, enabledTenantSvc, sessionStore, CancellationToken.None))
            .ExecuteAsync(realResetCtx);
        Assert.Equal(StatusCodes.Status403Forbidden, realResetCtx.Response.StatusCode);

        // Demo session calling reset past initial seed cooldown -> 200 OK, immediate second call -> 429 TooManyRequests
        fakeUtcNow = fakeUtcNow.AddSeconds(31);
        var okResetCtx = CreateCookieContext(ownerToken);
        okResetCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        await (await AuthEndpoints.HandleDemoResetAsync(okResetCtx, enabledMode, enabledTenantSvc, sessionStore, CancellationToken.None))
            .ExecuteAsync(okResetCtx);
        Assert.Equal(StatusCodes.Status200OK, okResetCtx.Response.StatusCode);

        var cooldownCtx = CreateCookieContext(ownerToken);
        cooldownCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        await (await AuthEndpoints.HandleDemoResetAsync(cooldownCtx, enabledMode, enabledTenantSvc, sessionStore, CancellationToken.None))
            .ExecuteAsync(cooldownCtx);
        Assert.Equal(StatusCodes.Status429TooManyRequests, cooldownCtx.Response.StatusCode);
    }

    [Fact]
    public async Task DemoGuards_BlockDangerousOrExternalActions_AndSimulateArca()
    {
        var (connection, factory) = await CreateMigratedDatabaseAsync();
        await using var dbConnection = connection;

        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var tenantUsers = new TenantUserService(factory, registry);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var demoMode = CreateEnabledDemoMode();
        var demoService = new DemoTenantService(
            factory, demoMode, bridge, registry, NullLogger<DemoTenantService>.Instance, isPostgresConfigured: true);

        await demoService.EnsureDemoReadyAsync();
        var demoOwner = await demoService.GetDemoUserAsync(DemoAccountRole.Owner);
        var demoCashier = await demoService.GetDemoUserAsync(DemoAccountRole.Employee);
        var issued = await sessionStore.IssueSessionForUserAsync(demoOwner, "Test");
        Assert.NotNull(issued);

        var accessor = new StubHttpContextAccessor
        {
            HttpContext = CreateCookieContext(issued!.RawToken)
        };
        var legacyStorage = DataStorageService.CreatePostgresBacked();
        var auth = new AuthService(legacyStorage, sessionStore, accessor);
        var planAccess = new PlanAccessService(auth);
        var tenantAccessor = new TenantStorageAccessor(auth, legacyStorage, registry, planAccess);

        // 1. Registration blocks reserved "demo" slug while enabled (and allows when disabled).
        var regService = new TenantRegistrationService(factory, registry, demoMode);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            regService.RegisterBusinessAsync("Otro Demo", "demo", "admin", "Clave123!"));

        var regServiceWhenDisabled = new TenantRegistrationService(
            factory, registry, new DemoModeService(new DemoOptions { Enabled = false }));
        // Different slug works; and even "demo" wouldn't be blocked by demoMode when disabled (still collides only if demo biz exists in DB).
        var createdOther = await regServiceWhenDisabled.RegisterBusinessAsync("Cafe Libre", "cafe-libre", "admin", "Clave123!");
        Assert.Equal("cafe-libre", createdOther.Business.Slug);

        // 2. Billing blocks Mercado Pago checkout, cancel, and reconcile without touching IMercadoPagoClient.
        var mpClient = new ThrowingMercadoPagoClient();
        var mpOptions = Options.Create(new MercadoPagoBillingOptions
        {
            Enabled = true,
            AccessToken = "APP_USR-test",
            WebhookSecret = "secret",
            AppBaseUrl = "https://gastroapp-a0no.onrender.com"
        });
        var subService = new BillingSubscriptionService(
            factory, mpOptions, mpClient, NullLogger<BillingSubscriptionService>.Instance, isPostgresConfigured: true, demoMode: demoMode);
        var billingService = new BillingService(auth, subService, demoMode);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            billingService.StartCheckoutAsync(PlanTier.Local, BillingCycle.Monthly, "test@example.com"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            billingService.CancelSubscriptionAsync(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            billingService.ReconcileReturnAsync("ref-1", null));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            subService.StartCheckoutAsync(demoOwner.BusinessId, demoOwner.Id, PlanTier.Local, BillingCycle.Monthly, "test@example.com"));
        Assert.Equal(0, mpClient.CallCount);

        // 3. Team guards protect demo-admin & demo-cajero while allowing creating another test user.
        var teamService = new TeamService(auth, planAccess, tenantUsers, sessionStore, demoMode);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            teamService.ChangeRoleAsync(demoCashier.Id, UserRole.Manager));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            teamService.SetActiveAsync(demoCashier.Id, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            teamService.ResetPasswordAsync(demoCashier.Id, "NuevaClave123!"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            teamService.SetPinAsync(demoCashier.Id, "9999"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            teamService.RevokeAllUserSessionsAsync(demoOwner.Id));

        var extraUser = await teamService.CreateMemberAsync("mozo-prueba", "Clave123!", UserRole.Waiter, pin: "2468");
        Assert.Equal("mozo-prueba", extraUser.Username);

        // 4. DataResetService blocks destructive wipe-to-zero on demo business.
        var resetService = new DataResetService(tenantAccessor, auth, demoMode);
        Assert.Throws<InvalidOperationException>(() => resetService.ResetAll(demoOwner));

        // 5. FiscalDocumentService authorizes with local simulated CAE/QR without calling IArcaClient.
        var arcaClient = new ThrowingArcaClient();
        var fiscalService = new FiscalDocumentService(tenantAccessor, arcaClient, auth, demoMode);
        var saleWithoutDoc = tenantAccessor.GetCurrent().Sales.OrderByDescending(s => s.Id).First();
        var issuedDoc = await fiscalService.QueueOrEmitForSaleAsync(saleWithoutDoc.Id, customer: null, actor: demoOwner, emitNow: true);
        Assert.Equal(FiscalDocumentStatus.Authorized, issuedDoc.Status);
        Assert.False(string.IsNullOrWhiteSpace(issuedDoc.Cae));
        Assert.False(string.IsNullOrWhiteSpace(issuedDoc.ArcaQrUrl));
        Assert.Equal(0, arcaClient.CallCount);
    }
}
