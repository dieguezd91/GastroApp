using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class PlanAccessAndBusinessPlanTests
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
    public async Task CreateBusinessAsync_DefaultsTo30DayRecetasTrial_WhileDefaultBusinessIsActiveSalon()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var defaultBusiness = await tenants.EnsureDefaultBusinessAsync();

        Assert.Equal(TenantService.DefaultBusinessSlug, defaultBusiness.Slug);
        Assert.Equal(PlanTier.Salon, defaultBusiness.PlanTier);
        Assert.Equal(SubscriptionStatus.Active, defaultBusiness.SubscriptionStatus);
        Assert.Null(defaultBusiness.TrialEndsAtUtc);

        var before = DateTime.UtcNow;
        var cafe = await tenants.CreateBusinessAsync("cafe-barrio", "Café del Barrio");
        var after = DateTime.UtcNow;

        Assert.Equal(PlanTier.Recetas, cafe.PlanTier);
        Assert.Equal(SubscriptionStatus.Trial, cafe.SubscriptionStatus);
        Assert.NotNull(cafe.TrialEndsAtUtc);
        Assert.InRange(
            cafe.TrialEndsAtUtc!.Value,
            before.AddDays(29.9),
            after.AddDays(30.1));

        var upgraded = await tenants.UpdatePlanAsync(
            cafe.Id,
            PlanTier.Local,
            SubscriptionStatus.Active,
            trialEndsAtUtc: null,
            currentPeriodEndsAtUtc: after.AddDays(30));

        Assert.Equal(PlanTier.Local, upgraded.PlanTier);
        Assert.Equal(SubscriptionStatus.Active, upgraded.SubscriptionStatus);
        Assert.Null(upgraded.TrialEndsAtUtc);
        Assert.NotNull(upgraded.CurrentPeriodEndsAtUtc);
    }

    [Fact]
    public async Task AuthService_ResolvesLiveCurrentBusinessAndBranchId_IsolatedPerCircuitAndTenant()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var tenantUsers = new TenantUserService(factory);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);

        var bizA = await tenants.CreateBusinessAsync("panaderia-sol", "Panadería Sol");
        var bizB = await tenants.CreateBusinessAsync(
            "birra-sur",
            "Birra Sur",
            planTier: PlanTier.Local,
            subscriptionStatus: SubscriptionStatus.Active);

        var branchA = bizA.Branches.Single();
        var branchB = bizB.Branches.Single();

        await tenantUsers.CreateUserAsync(bizA.Id, "dueno", "Secreta123!", UserRole.Owner, "Ana", branchA.Id);
        await tenantUsers.CreateUserAsync(bizB.Id, "dueno", "Secreta123!", UserRole.Owner, "Luis", branchB.Id);

        var dummyStorage = DataStorageService.CreatePostgresBacked();
        var dummyUsers = new UserService(dummyStorage);
        var authA = new AuthService(dummyUsers, sessionStore);
        var authB = new AuthService(dummyUsers, sessionStore);

        Assert.True(authA.Login("panaderia-sol", "dueno", "Secreta123!"));
        Assert.True(authB.Login("birra-sur", "dueno", "Secreta123!"));

        Assert.Equal(bizA.Id, authA.CurrentBusinessId);
        Assert.Equal(branchA.Id, authA.CurrentBranchId);
        Assert.Equal("Panadería Sol", authA.CurrentBusiness?.Name);
        Assert.Equal(PlanTier.Recetas, authA.CurrentBusiness?.PlanTier);

        Assert.Equal(bizB.Id, authB.CurrentBusinessId);
        Assert.Equal(branchB.Id, authB.CurrentBranchId);
        Assert.Equal("Birra Sur", authB.CurrentBusiness?.Name);
        Assert.Equal(PlanTier.Local, authB.CurrentBusiness?.PlanTier);

        var planA = new PlanAccessService(authA);
        var planB = new PlanAccessService(authB);

        Assert.True(planA.CanAccess(AppModule.RecipesAndCosts));
        Assert.False(planA.CanAccess(AppModule.PosAndCash));
        Assert.Throws<PlanAccessDeniedException>(() => planA.RequireModule(AppModule.PosAndCash));

        Assert.True(planB.CanAccess(AppModule.RecipesAndCosts));
        Assert.True(planB.CanAccess(AppModule.PosAndCash));
        Assert.False(planB.CanAccess(AppModule.SalonAndProduction));

        // Live plan upgrade is observed without re-login once the short-lived context cache is refreshed.
        await tenants.UpdatePlanAsync(bizA.Id, PlanTier.Local, SubscriptionStatus.Active);
        var notifiedCount = 0;
        authA.OnAuthStateChanged += () => notifiedCount++;
        authA.RefreshContext(notify: true);
        Assert.Equal(1, notifiedCount);
        Assert.True(planA.CanAccess(AppModule.PosAndCash));

        // Repeated reads inside one render reuse the cached context instead of re-querying the database.
        Assert.Same(authA.CurrentBusiness, authA.CurrentBusiness);
    }

    [Fact]
    public async Task PlanAccessService_AllowsBillingSettingsWhenExpiredOrSuspended_WhileKeepingOtherSettingsBlocked()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var tenantUsers = new TenantUserService(factory);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        var expiredBiz = await tenants.CreateBusinessAsync(
            "cafe-vencido",
            "Café Vencido",
            planTier: PlanTier.Recetas,
            subscriptionStatus: SubscriptionStatus.Trial,
            trialEndsAtUtc: DateTime.UtcNow.AddDays(-1));
        await tenantUsers.CreateUserAsync(expiredBiz.Id, "dueno", "Secreta123!", UserRole.Owner, "Dueño", expiredBiz.Branches.Single().Id);

        var auth = new AuthService(legacyStorage, sessionStore);
        Assert.True(auth.Login("cafe-vencido", "dueno", "Secreta123!"));

        var planAccess = new PlanAccessService(auth);
        Assert.False(planAccess.IsCurrentPlanActive);
        Assert.True(planAccess.CanAccessPath("/settings/billing"));
        Assert.True(planAccess.CanAccessPath("/settings/billing?checkout=return"));
        Assert.False(planAccess.CanAccessPath("/settings/fiscal"));
        Assert.False(planAccess.CanAccessPath("/settings/reset"));

        // PastDue and Suspended businesses keep /settings/billing accessible while other settings stay blocked.
        await tenants.UpdatePlanAsync(expiredBiz.Id, PlanTier.Local, SubscriptionStatus.PastDue);
        auth.RefreshContext();
        Assert.True(planAccess.CanAccessPath("/settings/billing"));
        Assert.False(planAccess.CanAccessPath("/settings/fiscal"));
        Assert.False(planAccess.CanAccessPath("/settings/reset"));

        await tenants.UpdatePlanAsync(expiredBiz.Id, PlanTier.Local, SubscriptionStatus.Suspended);
        auth.RefreshContext();
        Assert.True(planAccess.CanAccessPath("/settings/billing"));
        Assert.False(planAccess.CanAccessPath("/settings/fiscal"));
        Assert.False(planAccess.CanAccessPath("/settings/reset"));
    }

    [Fact]
    public void PlanAccessService_EnforcesTrialExpiry_SuspendedStatus_AndRouteMapping()
    {
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        var activeTrial = new Business
        {
            Id = 10,
            Slug = "trial-ok",
            Name = "Trial OK",
            PlanTier = PlanTier.Recetas,
            SubscriptionStatus = SubscriptionStatus.Trial,
            TrialEndsAtUtc = now.AddDays(10),
            IsActive = true
        };

        var expiredTrial = new Business
        {
            Id = 11,
            Slug = "trial-expired",
            Name = "Trial Expired",
            PlanTier = PlanTier.Recetas,
            SubscriptionStatus = SubscriptionStatus.Trial,
            TrialEndsAtUtc = now.AddMinutes(-1),
            IsActive = true
        };

        var suspendedSalon = new Business
        {
            Id = 12,
            Slug = "suspended",
            Name = "Suspended",
            PlanTier = PlanTier.Salon,
            SubscriptionStatus = SubscriptionStatus.Suspended,
            IsActive = true
        };

        Assert.True(PlanAccessService.IsPlanActive(activeTrial, now));
        Assert.False(PlanAccessService.IsTrialExpired(activeTrial, now));
        Assert.Equal(10, PlanAccessService.GetTrialDaysRemaining(activeTrial, now));
        Assert.True(PlanAccessService.CanAccess(activeTrial, AppModule.RecipesAndCosts, now));
        Assert.False(PlanAccessService.CanAccess(activeTrial, AppModule.PosAndCash, now));

        Assert.False(PlanAccessService.IsPlanActive(expiredTrial, now));
        Assert.True(PlanAccessService.IsTrialExpired(expiredTrial, now));
        Assert.Equal(0, PlanAccessService.GetTrialDaysRemaining(expiredTrial, now));
        Assert.False(PlanAccessService.CanAccess(expiredTrial, AppModule.RecipesAndCosts, now));

        Assert.False(PlanAccessService.IsPlanActive(suspendedSalon, now));
        Assert.False(PlanAccessService.CanAccess(suspendedSalon, AppModule.RecipesAndCosts, now));
        Assert.False(PlanAccessService.CanAccess(suspendedSalon, AppModule.SalonAndProduction, now));

        Assert.Equal(AppModule.RecipesAndCosts, PlanAccessService.ResolveModuleForPath("/recipes"));
        Assert.Equal(AppModule.RecipesAndCosts, PlanAccessService.ResolveModuleForPath("/ingredients/4/movements"));
        Assert.Equal(AppModule.RecipesAndCosts, PlanAccessService.ResolveModuleForPath("/stock/count"));
        Assert.Equal(AppModule.RecipesAndCosts, PlanAccessService.ResolveModuleForPath("/products"));
        Assert.Equal(AppModule.RecipesAndCosts, PlanAccessService.ResolveModuleForPath("/product-categories"));
        Assert.Equal(AppModule.RecipesAndCosts, PlanAccessService.ResolveModuleForPath("/suppliers"));
        Assert.Equal(AppModule.RecipesAndCosts, PlanAccessService.ResolveModuleForPath("/invoices"));

        Assert.Equal(AppModule.PosAndCash, PlanAccessService.ResolveModuleForPath("/sales"));
        Assert.Equal(AppModule.PosAndCash, PlanAccessService.ResolveModuleForPath("/sales/history"));
        Assert.Equal(AppModule.PosAndCash, PlanAccessService.ResolveModuleForPath("/cash"));
        Assert.Equal(AppModule.PosAndCash, PlanAccessService.ResolveModuleForPath("/cash/history"));
        Assert.Equal(AppModule.PosAndCash, PlanAccessService.ResolveModuleForPath("/summary"));

        Assert.Null(PlanAccessService.ResolveModuleForPath("/"));
        Assert.Null(PlanAccessService.ResolveModuleForPath("/login"));
        Assert.Null(PlanAccessService.ResolveModuleForPath("/register"));
        Assert.Null(PlanAccessService.ResolveModuleForPath("/settings/fiscal"));
    }
}
