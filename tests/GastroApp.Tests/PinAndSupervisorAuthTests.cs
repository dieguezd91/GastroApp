using System.Reflection;
using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Pages;
using GastroApp.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Tests;

public class PinAndSupervisorAuthTests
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

    private static string ExtractCookieToken(string setCookieHeader)
    {
        var tokenPart = setCookieHeader.Split(';')[0];
        return Uri.UnescapeDataString(tokenPart[(AuthEndpoints.SessionCookieName.Length + 1)..]);
    }

    [Fact]
    public async Task TenantUserService_PinOperators_AuthenticateByPin_AndVerifySupervisorPin_EnforceTenantAndRoleIsolation()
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

        var biz1 = await tenants.CreateBusinessAsync("cafe-norte", "Café Norte");
        var owner1 = await tenantUsers.EnsureDefaultOwnerAsync(biz1.Id);
        await tenantUsers.SetPinAsync(biz1.Id, owner1.Id, "1234", owner1);
        var manager1 = await tenantUsers.CreateUserAsync(biz1.Id, "encargado1", "Clave123!", UserRole.Manager, pin: "2345", actor: owner1);
        var cashier1 = await tenantUsers.CreateUserAsync(biz1.Id, "cajero1", "Clave123!", UserRole.Cashier, pin: "3456", actor: owner1);
        var inactive1 = await tenantUsers.CreateUserAsync(biz1.Id, "inactivo1", "Clave123!", UserRole.Cashier, pin: "4567", actor: owner1);
        await tenantUsers.SetUserActiveAsync(biz1.Id, inactive1.Id, false, owner1);
        await tenantUsers.CreateUserAsync(biz1.Id, "sinpin1", "Clave123!", UserRole.Cashier, actor: owner1);

        var biz2 = await tenants.CreateBusinessAsync("roti-sur", "Rotisería Sur");
        var owner2 = await tenantUsers.EnsureDefaultOwnerAsync(biz2.Id);
        await tenantUsers.SetPinAsync(biz2.Id, owner2.Id, "9999", owner2);

        IReadOnlyList<PinOperatorInfo> ops = await tenantUsers.GetPinOperatorsAsync(biz1.Id);
        Assert.Equal([owner1.Id, manager1.Id, cashier1.Id], ops.Select(o => o.UserId).OrderBy(id => id).ToArray());

        // Same-tenant PIN authentication
        var authCashier = await tenantUsers.AuthenticateByPinAsync(biz1.Id, cashier1.Id, "3456");
        Assert.NotNull(authCashier);
        Assert.Equal(cashier1.Id, authCashier!.Id);

        Assert.Null(await tenantUsers.AuthenticateByPinAsync(biz1.Id, cashier1.Id, "0000"));
        Assert.Null(await tenantUsers.AuthenticateByPinAsync(biz1.Id, cashier1.Id, "abc"));
        Assert.Null(await tenantUsers.AuthenticateByPinAsync(biz1.Id, inactive1.Id, "4567"));

        // Cross-tenant isolation: owner2 cannot authenticate under biz1
        Assert.Null(await tenantUsers.AuthenticateByPinAsync(biz1.Id, owner2.Id, "9999"));

        // Supervisor verification: Owner/Manager succeed; Cashier & cross-tenant owner rejected
        var verifiedMgr = await tenantUsers.VerifySupervisorPinAsync(biz1.Id, "2345");
        Assert.NotNull(verifiedMgr);
        Assert.Equal(manager1.Id, verifiedMgr!.Id);

        Assert.Null(await tenantUsers.VerifySupervisorPinAsync(biz1.Id, "3456")); // Cashier lacks AuthorizeSupervisorAction
        Assert.Null(await tenantUsers.VerifySupervisorPinAsync(biz1.Id, "9999")); // Wrong business
        Assert.Null(await tenantUsers.VerifySupervisorPinAsync(biz1.Id, "2345", owner1.Id)); // Specific supervisor mismatch
        Assert.NotNull(await tenantUsers.VerifySupervisorPinAsync(biz1.Id, "2345", manager1.Id));
    }

    [Fact]
    public async Task PinSwitchEndpoint_AndSessionStores_RotateCookie_RevokeOldSession_AndRejectCrossTenant()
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

        var biz1 = await tenants.CreateBusinessAsync("pizzeria-a", "Pizzería A");
        var owner1 = await tenantUsers.EnsureDefaultOwnerAsync(biz1.Id);
        var cashier1 = await tenantUsers.CreateUserAsync(biz1.Id, "cajeroa", "Clave123!", UserRole.Cashier, pin: "5678", actor: owner1);

        var biz2 = await tenants.CreateBusinessAsync("pizzeria-b", "Pizzería B");
        var owner2 = await tenantUsers.EnsureDefaultOwnerAsync(biz2.Id);
        await tenantUsers.SetPinAsync(biz2.Id, owner2.Id, "8888", owner2);

        var store = new PostgresAuthSessionStore(factory, tenantUsers);
        var issuedOwner = await store.AuthenticateAsync("pizzeria-a", owner1.Username, "admin");
        Assert.NotNull(issuedOwner);

        var requestServices = new ServiceCollection().AddLogging().BuildServiceProvider();

        // Missing CSRF -> 400
        var noCsrfCtx = new DefaultHttpContext { RequestServices = requestServices };
        var noCsrfResult = await AuthEndpoints.HandlePinSwitchAsync(
            noCsrfCtx, new PinSwitchRequest(cashier1.Id, "5678"), store, CancellationToken.None);
        await noCsrfResult.ExecuteAsync(noCsrfCtx);
        Assert.Equal(StatusCodes.Status400BadRequest, noCsrfCtx.Response.StatusCode);

        // Missing cookie -> 401
        var noCookieCtx = new DefaultHttpContext { RequestServices = requestServices };
        noCookieCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        var noCookieResult = await AuthEndpoints.HandlePinSwitchAsync(
            noCookieCtx, new PinSwitchRequest(cashier1.Id, "5678"), store, CancellationToken.None);
        await noCookieResult.ExecuteAsync(noCookieCtx);
        Assert.Equal(StatusCodes.Status401Unauthorized, noCookieCtx.Response.StatusCode);

        // Cross-tenant target userId with valid PIN in biz2 -> 401 and keeps old session alive
        var crossTenantCtx = new DefaultHttpContext { RequestServices = requestServices };
        crossTenantCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        crossTenantCtx.Request.Headers.Cookie = $"{AuthEndpoints.SessionCookieName}={issuedOwner!.RawToken}";
        var crossTenantResult = await AuthEndpoints.HandlePinSwitchAsync(
            crossTenantCtx, new PinSwitchRequest(owner2.Id, "8888"), store, CancellationToken.None);
        await crossTenantResult.ExecuteAsync(crossTenantCtx);
        Assert.Equal(StatusCodes.Status401Unauthorized, crossTenantCtx.Response.StatusCode);
        Assert.NotNull(store.HydrateFromRawToken(issuedOwner.RawToken, out _));

        // Valid same-tenant switch -> 200, rotates cookie, revokes old session
        var okCtx = new DefaultHttpContext { RequestServices = requestServices };
        okCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        okCtx.Request.Headers.Cookie = $"{AuthEndpoints.SessionCookieName}={issuedOwner.RawToken}";
        var okResult = await AuthEndpoints.HandlePinSwitchAsync(
            okCtx, new PinSwitchRequest(cashier1.Id, "5678"), store, CancellationToken.None);
        await okResult.ExecuteAsync(okCtx);
        Assert.Equal(StatusCodes.Status200OK, okCtx.Response.StatusCode);

        var setCookie = okCtx.Response.Headers.SetCookie.ToString();
        var rotatedToken = ExtractCookieToken(setCookie);
        Assert.NotEqual(issuedOwner.RawToken, rotatedToken);
        Assert.Null(store.HydrateFromRawToken(issuedOwner.RawToken, out _));

        var hydratedTarget = store.HydrateFromRawToken(rotatedToken, out var newSessionId);
        Assert.NotNull(hydratedTarget);
        Assert.Equal(cashier1.Id, hydratedTarget!.Id);
        Assert.Equal(biz1.Id, hydratedTarget.BusinessId);
        Assert.NotEqual(issuedOwner.SessionId, newSessionId);

        // InMemoryAuthSessionStore parity + AuthService.SwitchOperatorByPin fallback
        var tempPath = Path.Combine(Path.GetTempPath(), $"gastro-pin-{Guid.NewGuid():N}.json");
        var storage = new DataStorageService(tempPath);
        storage.Users.Clear();
        var userService = new UserService(storage);
        userService.Add(new User { Username = "dueno", PasswordHash = "Clave123!", Role = UserRole.Owner, PinHash = BCrypt.Net.BCrypt.HashPassword("1111") });
        userService.Add(new User { Username = "cajero", PasswordHash = "Clave123!", Role = UserRole.Cashier, PinHash = BCrypt.Net.BCrypt.HashPassword("2222") });
        var localOwner = userService.GetByUsername("dueno")!;
        var localCashier = userService.GetByUsername("cajero")!;

        var inMemoryStore = new InMemoryAuthSessionStore(userService);
        var localIssued = await inMemoryStore.AuthenticateAsync(null, "dueno", "Clave123!");
        Assert.NotNull(localIssued);
        var localSwitched = await inMemoryStore.SwitchOperatorByPinAsync(localIssued!.RawToken, localCashier.Id, "2222", "POS", "127.0.0.1");
        Assert.NotNull(localSwitched);
        Assert.Null(inMemoryStore.HydrateFromRawToken(localIssued.RawToken, out _));
        Assert.Equal(localCashier.Id, inMemoryStore.HydrateFromRawToken(localSwitched!.RawToken, out _)!.Id);

        // Direct fallback circuit switch (without session store)
        var circuitAuth = new AuthService(storage);
        Assert.True(circuitAuth.Login("dueno", "Clave123!"));
        Assert.False(circuitAuth.SwitchOperatorByPin(localCashier.Id, "9999"));
        Assert.True(circuitAuth.SwitchOperatorByPin(localCashier.Id, "2222"));
        Assert.Equal(localCashier.Id, circuitAuth.CurrentUser!.Id);
    }

    [Fact]
    public async Task SaleService_DiscountSupervisorPolicy_EnforcesThreshold_AndRecordsAuthorizer()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"gastro-sup-{Guid.NewGuid():N}.json");
        var storage = new DataStorageService(tempPath);
        storage.Users.Clear();
        storage.Products.Clear();
        storage.Sales.Clear();
        storage.CashRegisters.Clear();
        storage.CashMovements.Clear();

        var userService = new UserService(storage);
        userService.Add(new User { Username = "owner", PasswordHash = "Clave123!", Role = UserRole.Owner, PinHash = BCrypt.Net.BCrypt.HashPassword("1111") });
        userService.Add(new User { Username = "mgr", PasswordHash = "Clave123!", Role = UserRole.Manager, PinHash = BCrypt.Net.BCrypt.HashPassword("2222") });
        userService.Add(new User { Username = "cashier", PasswordHash = "Clave123!", Role = UserRole.Cashier, PinHash = BCrypt.Net.BCrypt.HashPassword("3333") });
        var owner = storage.Users.Single(u => u.Username == "owner");
        var manager = storage.Users.Single(u => u.Username == "mgr");
        var cashier = storage.Users.Single(u => u.Username == "cashier");

        storage.Products.Add(new Product { Id = 1, Name = "Burger", Price = 1000m, IsActive = true });
        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        var recipeService = new RecipeService(storage, invoices);
        var saleService = new SaleService(storage);
        saleService.SetRecipeService(recipeService);
        saleService.SetIngredientService(ingredients);
        var cashService = new CashRegisterService(storage, saleService);
        cashService.Open(1000m);
        var settingsService = new BusinessSettingsService(storage, recipeService);

        Sale MakeSale(DiscountType saleDiscType = DiscountType.None, decimal saleDiscVal = 0m,
            DiscountType lineDiscType = DiscountType.None, decimal lineDiscVal = 0m)
        {
            var sale = new Sale
            {
                DiscountType = saleDiscType,
                DiscountValue = saleDiscVal,
                Items =
                [
                    new SaleItem
                    {
                        ProductId = 1,
                        ProductName = "Burger",
                        Price = 1000m,
                        Quantity = 1,
                        DiscountType = lineDiscType,
                        DiscountValue = lineDiscVal
                    }
                ]
            };
            sale.Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = sale.Total, ReceivedAmount = sale.Total }];
            return sale;
        }

        // Policy disabled by default: cashier 25% works without supervisor
        var freeSale = MakeSale(DiscountType.Percentage, 25m);
        saleService.Add(freeSale, cashier);
        Assert.Null(freeSale.DiscountAuthorizedByUserId);

        // Enable policy: max cashier discount 10%
        settingsService.UpdateOperationalSettings(new BusinessOperationalSettings
        {
            RequireSupervisorPinForDiscounts = true,
            MaxCashierDiscountPercent = 10m
        }, owner);

        // <= 10% requires no supervisor
        var allowedSale = MakeSale(DiscountType.Percentage, 10m);
        Assert.False(saleService.RequiresSupervisorDiscountAuthorization(allowedSale, cashier));
        saleService.Add(allowedSale, cashier);
        Assert.Null(allowedSale.DiscountAuthorizedByUserId);

        // > 10% sale discount requires supervisor and resists pre-populated spoofing
        var blockedSale = MakeSale(DiscountType.Percentage, 15m);
        blockedSale.DiscountAuthorizedByUserId = owner.Id;
        blockedSale.DiscountAuthorizedByUsername = owner.Username;
        Assert.True(saleService.RequiresSupervisorDiscountAuthorization(blockedSale, cashier));
        Assert.Throws<UnauthorizedAccessException>(() => saleService.Add(blockedSale, cashier));
        Assert.Null(blockedSale.DiscountAuthorizedByUserId);

        // > 10% line discount also requires supervisor; cashier authorizer rejected
        var lineDiscountSale = MakeSale(lineDiscType: DiscountType.Fixed, lineDiscVal: 150m);
        Assert.True(saleService.RequiresSupervisorDiscountAuthorization(lineDiscountSale, cashier));
        Assert.Throws<UnauthorizedAccessException>(() => saleService.Add(lineDiscountSale, cashier, cashier));

        // Manager supervisor authorization succeeds and records UserId/Username
        saleService.Add(lineDiscountSale, cashier, manager);
        Assert.Equal(manager.Id, lineDiscountSale.DiscountAuthorizedByUserId);
        Assert.Equal("mgr", lineDiscountSale.DiscountAuthorizedByUsername);

        // Owner/Manager selling directly does not require a second supervisor
        var ownerSale = MakeSale(DiscountType.Percentage, 30m);
        Assert.False(saleService.RequiresSupervisorDiscountAuthorization(ownerSale, owner));
        saleService.Add(ownerSale, owner);
        Assert.Null(ownerSale.DiscountAuthorizedByUserId);

        // SupervisorAuthorizationService fallback verification
        var supService = new SupervisorAuthorizationService(storage);
        var localOps = await supService.GetPinOperatorsAsync();
        Assert.Equal(3, localOps.Count);
        Assert.Null(await supService.VerifySupervisorPinAsync("3333")); // Cashier PIN rejected
        Assert.Null(await supService.VerifySupervisorPinAsync("0000"));
        var verifiedOwner = await supService.VerifySupervisorPinAsync("1111");
        Assert.NotNull(verifiedOwner);
        Assert.Equal(owner.Id, verifiedOwner!.Id);
    }

    [Fact]
    public void BusinessSettingsPage_EnforcesAuthenticationAndManageFiscalSettingsPermission()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"gastro-bizpage-{Guid.NewGuid():N}.json");
        var storage = new DataStorageService(tempPath);
        storage.Users.Clear();
        var userService = new UserService(storage);
        userService.Add(new User { Username = "owner", PasswordHash = "Clave123!", Role = UserRole.Owner });
        userService.Add(new User { Username = "cashier", PasswordHash = "Clave123!", Role = UserRole.Cashier });
        var settingsService = new BusinessSettingsService(storage, new RecipeService(storage, new InvoiceService(storage)));

        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        void InvokeInit(BusinessSettingsPage page) => typeof(BusinessSettingsPage).GetMethod("OnInitialized", flags)!.Invoke(page, null);
        void BindPage(BusinessSettingsPage page, AuthService auth, TestNavigation nav)
        {
            typeof(BusinessSettingsPage).GetProperty("AuthService", flags)!.SetValue(page, auth);
            typeof(BusinessSettingsPage).GetProperty("Navigation", flags)!.SetValue(page, nav);
            typeof(BusinessSettingsPage).GetProperty("BusinessSettingsService", flags)!.SetValue(page, settingsService);
        }

        // Unauthenticated -> /login
        var unauthPage = new BusinessSettingsPage();
        var unauthNav = new TestNavigation();
        BindPage(unauthPage, new AuthService(userService), unauthNav);
        InvokeInit(unauthPage);
        Assert.Equal("/login", unauthNav.Destination);

        // Cashier -> /unauthorized
        var cashierAuth = new AuthService(userService);
        Assert.True(cashierAuth.Login("cashier", "Clave123!"));
        var cashierPage = new BusinessSettingsPage();
        var cashierNav = new TestNavigation();
        BindPage(cashierPage, cashierAuth, cashierNav);
        InvokeInit(cashierPage);
        Assert.Equal("/unauthorized", cashierNav.Destination);

        // Owner -> loads operational settings and checklist without redirecting
        var ownerAuth = new AuthService(userService);
        Assert.True(ownerAuth.Login("owner", "Clave123!"));
        var ownerPage = new BusinessSettingsPage();
        var ownerNav = new TestNavigation();
        BindPage(ownerPage, ownerAuth, ownerNav);
        InvokeInit(ownerPage);
        Assert.Null(ownerNav.Destination);
    }
}
