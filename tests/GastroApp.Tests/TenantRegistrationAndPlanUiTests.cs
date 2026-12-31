using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class TenantRegistrationAndPlanUiTests
{
    private sealed class SqliteDbContextFactory : IDbContextFactory<GastroDbContext>
    {
        private readonly DbContextOptions<GastroDbContext> _options;

        public SqliteDbContextFactory(DbContextOptions<GastroDbContext> options)
        {
            _options = options;
        }

        public GastroDbContext CreateDbContext() => new(_options);
    }

    private static async Task<(SqliteConnection Connection, IDbContextFactory<GastroDbContext> Factory)> CreateMigratedFactoryAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<GastroDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        IDbContextFactory<GastroDbContext> factory = new SqliteDbContextFactory(options);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        return (connection, factory);
    }

    [Fact]
    public async Task RegisterBusinessAsync_CreatesAtomicTenantWith30DayRecetasTrial_AndRollsBackOnError()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var registration = new TenantRegistrationService(factory);
        var tenantUsers = new TenantUserService(factory);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        // Short password fails before creating any business or branch rows.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registration.RegisterBusinessAsync("Café Fallido", "cafe-fallido", "owner", "123"));

        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            Assert.False(await verifyDb.Businesses.AnyAsync(b => b.Slug == "cafe-fallido"));
        }

        // Valid signup creates business + main branch + owner + clean workspace atomically.
        var created = await registration.RegisterBusinessAsync(
            "Café Esquina",
            "cafe-esquina",
            "sofia",
            "ClaveSegura123",
            "Sofía Gómez",
            TaxCondition.Monotributista);

        Assert.Equal("cafe-esquina", created.Business.Slug);
        Assert.Equal(PlanTier.Recetas, created.Business.PlanTier);
        Assert.Equal(SubscriptionStatus.Trial, created.Business.SubscriptionStatus);
        Assert.NotNull(created.Business.TrialEndsAtUtc);
        Assert.Equal(UserRole.Owner, created.Owner.Role);
        Assert.Equal(created.MainBranch.Id, created.Owner.DefaultBranchId);

        // Duplicate slug is rejected cleanly.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registration.RegisterBusinessAsync("Otro Café", "cafe-esquina", "otra", "ClaveSegura123"));

        // New owner logs into an isolated clean workspace with Tier 1 gating enforced.
        var auth = new AuthService(legacyStorage, sessionStore);
        Assert.True(auth.Login("cafe-esquina", "sofia", "ClaveSegura123"));

        var planAccess = new PlanAccessService(auth);
        Assert.True(planAccess.CanAccess(AppModule.RecipesAndCosts));
        Assert.False(planAccess.CanAccess(AppModule.PosAndCash));
        Assert.True(planAccess.CanAccessPath("/recipes"));
        Assert.False(planAccess.CanAccessPath("/sales"));
        Assert.False(planAccess.CanAccessPath("/cash"));
        Assert.InRange(planAccess.TrialDaysRemaining ?? 0, 29, 30);

        var accessor = new TenantStorageAccessor(auth, legacyStorage, registry);
        var products = new ProductService(accessor);
        Assert.Empty(products.GetAll());
    }

    [Fact]
    public async Task AuthEndpoints_HandleRegisterAsync_EnforcesCsrf_RejectsJsonMode_AndSetsSessionCookie()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var registration = new TenantRegistrationService(factory);
        var tenantUsers = new TenantUserService(factory);
        var pgStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var legacyStorage = DataStorageService.CreatePostgresBacked();
        var inMemoryStore = new InMemoryAuthSessionStore(legacyStorage);

        var req = new AuthRegisterRequest("Rotisería Centro", "rotiseria-centro", "martin", "Secreta123", "Martín", TaxCondition.Monotributista);

        // Missing CSRF header -> 400 BadRequest.
        var noCsrfContext = new DefaultHttpContext();
        var noCsrfResult = await AuthEndpoints.HandleRegisterAsync(noCsrfContext, req, registration, pgStore, CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)noCsrfResult).StatusCode);

        // Legacy JSON mode without PostgreSQL -> 503 ServiceUnavailable.
        var jsonModeContext = new DefaultHttpContext();
        jsonModeContext.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        var jsonModeResult = await AuthEndpoints.HandleRegisterAsync(jsonModeContext, req, registration, inMemoryStore, CancellationToken.None);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ((IStatusCodeHttpResult)jsonModeResult).StatusCode);

        // Valid PostgreSQL request -> 200 OK + HttpOnly session cookie issued.
        var okContext = new DefaultHttpContext();
        okContext.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        var okResult = await AuthEndpoints.HandleRegisterAsync(okContext, req, registration, pgStore, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)okResult).StatusCode);
        Assert.Contains(AuthEndpoints.SessionCookieName + "=", okContext.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task RegisterBusinessAsync_StartsTrialOnChosenPlan_DefaultsToRecetas_AndRejectsUndefinedPlans()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var registration = new TenantRegistrationService(factory);

        var local = await registration.RegisterBusinessAsync(
            "Bodegón Norte", "bodegon-norte", "dueno", "Secreta123", planTier: PlanTier.Local);
        Assert.Equal(PlanTier.Local, local.Business.PlanTier);
        Assert.Equal(SubscriptionStatus.Trial, local.Business.SubscriptionStatus);
        Assert.NotNull(local.Business.TrialEndsAtUtc);

        var defaulted = await registration.RegisterBusinessAsync(
            "Café Sur", "cafe-sur", "dueno", "Secreta123");
        Assert.Equal(PlanTier.Recetas, defaulted.Business.PlanTier);

        var salon = await registration.RegisterBusinessAsync(
            "Salón Uno", "salon-uno", "dueno", "Secreta123", planTier: PlanTier.Salon);
        Assert.Equal(PlanTier.Salon, salon.Business.PlanTier);
        Assert.True(PlanAccessService.CanAccess(salon.Business, AppModule.SalonAndProduction));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registration.RegisterBusinessAsync("Plan Raro", "plan-raro", "dueno", "Secreta123", planTier: (PlanTier)99));

        await using var verifyDb = await factory.CreateDbContextAsync();
        Assert.False(await verifyDb.Businesses.AnyAsync(b => b.Slug == "plan-raro"));
        Assert.Equal(PlanTier.Local, (await verifyDb.Businesses.SingleAsync(b => b.Slug == "bodegon-norte")).PlanTier);
    }

    [Fact]
    public async Task AuthEndpoints_HandleRegisterAsync_PassesChosenPlan_AndRejectsUndefinedPlanWithBadRequest()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var registration = new TenantRegistrationService(factory);
        var pgStore = new PostgresAuthSessionStore(factory, new TenantUserService(factory));

        var undefinedContext = new DefaultHttpContext();
        undefinedContext.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        var undefinedReq = new AuthRegisterRequest("Plan Raro", "plan-raro", "dueno", "Secreta123", PlanTier: (PlanTier)99);
        var undefinedResult = await AuthEndpoints.HandleRegisterAsync(undefinedContext, undefinedReq, registration, pgStore, CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, ((IStatusCodeHttpResult)undefinedResult).StatusCode);

        var salonContext = new DefaultHttpContext();
        salonContext.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        var salonReq = new AuthRegisterRequest("Salón Tres", "salon-tres", "dueno", "Secreta123", PlanTier: PlanTier.Salon);
        var salonResult = await AuthEndpoints.HandleRegisterAsync(salonContext, salonReq, registration, pgStore, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)salonResult).StatusCode);

        await using var verifyDb = await factory.CreateDbContextAsync();
        Assert.Equal(PlanTier.Salon, (await verifyDb.Businesses.SingleAsync(b => b.Slug == "salon-tres")).PlanTier);
        Assert.False(await verifyDb.Businesses.AnyAsync(b => b.Slug == "plan-raro"));
    }
}
