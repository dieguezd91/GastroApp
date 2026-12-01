using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class TeamManagementTests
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
    public async Task ResetPasswordAndPin_UpdatesCredentials_RevokesSessions_AndValidatesPinFormat()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var registration = new TenantRegistrationService(factory);
        var tenantUsers = new TenantUserService(factory);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        var reg = await registration.RegisterBusinessAsync("Panadería Norte", "panaderia-norte", "dueno", "ClaveInicial1", "Dueño", TaxCondition.Monotributista);

        var ownerAuth = new AuthService(legacyStorage, sessionStore);
        Assert.True(ownerAuth.Login("panaderia-norte", "dueno", "ClaveInicial1"));
        var teamService = new TeamService(ownerAuth, new PlanAccessService(ownerAuth), tenantUsers, sessionStore);

        var cashier = await teamService.CreateMemberAsync("caja1", "Secreta123", UserRole.Cashier, "Sofía", "1234");
        Assert.NotNull(cashier.PinHash);
        Assert.True(BCrypt.Net.BCrypt.Verify("1234", cashier.PinHash));

        // Cashier logs in to create an active persisted session.
        var cashierAuth = new AuthService(legacyStorage, sessionStore);
        Assert.True(cashierAuth.Login("panaderia-norte", "caja1", "Secreta123"));
        var cashierSessionId = cashierAuth.CurrentSessionId!.Value;

        var overviewBefore = await teamService.GetOverviewAsync();
        Assert.True(overviewBefore.IsPersistenceAvailable);
        Assert.Contains(overviewBefore.ActiveSessions, s => s.Id == cashierSessionId);

        // Reset password -> revokes cashier's active session and invalidates old password.
        await teamService.ResetPasswordAsync(cashier.Id, "NuevaClave99");
        Assert.Null(sessionStore.ResolveSessionContext(cashierSessionId));
        Assert.Null(await tenantUsers.AuthenticateAsync("panaderia-norte", "caja1", "Secreta123"));
        Assert.NotNull(await tenantUsers.AuthenticateAsync("panaderia-norte", "caja1", "NuevaClave99"));

        // Invalid PIN rejected; valid 6-digit PIN saved; blank clears PIN.
        await Assert.ThrowsAsync<InvalidOperationException>(() => teamService.SetPinAsync(cashier.Id, "12ab"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => teamService.SetPinAsync(cashier.Id, "123"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => teamService.SetPinAsync(cashier.Id, "1234567"));

        await teamService.SetPinAsync(cashier.Id, "654321");
        var updatedUsers = await tenantUsers.GetUsersAsync(reg.Business.Id);
        var updatedCashier = updatedUsers.Single(u => u.Id == cashier.Id);
        Assert.True(BCrypt.Net.BCrypt.Verify("654321", updatedCashier.PinHash));

        await teamService.SetPinAsync(cashier.Id, "");
        updatedUsers = await tenantUsers.GetUsersAsync(reg.Business.Id);
        Assert.Null(updatedUsers.Single(u => u.Id == cashier.Id).PinHash);
    }

    [Fact]
    public async Task TeamService_EnforcesOwnerHierarchy_LastOwnerGuard_CrossTenantIsolation_PlanExpiry_AndJsonMode()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var registration = new TenantRegistrationService(factory);
        var tenantUsers = new TenantUserService(factory);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        var regA = await registration.RegisterBusinessAsync("Café A", "cafe-a", "dueno_a", "Secreta123", "Dueño A", TaxCondition.Monotributista);
        var regB = await registration.RegisterBusinessAsync("Café B", "cafe-b", "dueno_b", "Secreta123", "Dueño B", TaxCondition.Monotributista);

        var managerA = await tenantUsers.CreateUserAsync(regA.Business.Id, "encargado_a", "Secreta123", UserRole.Manager, "Encargado A", regA.MainBranch.Id, actor: regA.Owner);

        // Manager can create operational staff (Cashier) but cannot touch Owner/Admin accounts.
        var managerAuth = new AuthService(legacyStorage, sessionStore);
        Assert.True(managerAuth.Login("cafe-a", "encargado_a", "Secreta123"));
        var managerTeam = new TeamService(managerAuth, new PlanAccessService(managerAuth), tenantUsers, sessionStore);

        var waiterA = await managerTeam.CreateMemberAsync("mozo_a", "Secreta123", UserRole.Waiter, "Mozo");
        Assert.Equal(UserRole.Waiter, waiterA.Role);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => managerTeam.CreateMemberAsync("otro_admin", "Secreta123", UserRole.Admin));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => managerTeam.ChangeRoleAsync(waiterA.Id, UserRole.Owner));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => managerTeam.ResetPasswordAsync(regA.Owner.Id, "Hack1234"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => managerTeam.SetPinAsync(regA.Owner.Id, "9999"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => managerTeam.RevokeAllUserSessionsAsync(regA.Owner.Id));

        // Cashier has no ManageTeam permission.
        await managerTeam.CreateMemberAsync("caja_a", "Secreta123", UserRole.Cashier);
        var cashierAuth = new AuthService(legacyStorage, sessionStore);
        Assert.True(cashierAuth.Login("cafe-a", "caja_a", "Secreta123"));
        var cashierTeam = new TeamService(cashierAuth, new PlanAccessService(cashierAuth), tenantUsers, sessionStore);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => cashierTeam.GetOverviewAsync());

        // Owner cannot demote or deactivate the last active Owner.
        var ownerAAuth = new AuthService(legacyStorage, sessionStore);
        Assert.True(ownerAAuth.Login("cafe-a", "dueno_a", "Secreta123"));
        var ownerATeam = new TeamService(ownerAAuth, new PlanAccessService(ownerAAuth), tenantUsers, sessionStore);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ownerATeam.ChangeRoleAsync(regA.Owner.Id, UserRole.Manager));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ownerATeam.SetActiveAsync(regA.Owner.Id, false));

        // Cross-tenant isolation: Owner B cannot touch Tenant A users or sessions.
        var ownerBAuth = new AuthService(legacyStorage, sessionStore);
        Assert.True(ownerBAuth.Login("cafe-b", "dueno_b", "Secreta123"));
        var ownerBTeam = new TeamService(ownerBAuth, new PlanAccessService(ownerBAuth), tenantUsers, sessionStore);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ownerBTeam.ResetPasswordAsync(waiterA.Id, "OtraClave1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ownerBTeam.SetPinAsync(waiterA.Id, "1234"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ownerBTeam.ChangeRoleAsync(waiterA.Id, UserRole.Cashier));

        // Expired trial blocks TeamService via PlanAccessDeniedException.
        await tenants.UpdatePlanAsync(
            regA.Business.Id,
            PlanTier.Recetas,
            SubscriptionStatus.Trial,
            trialEndsAtUtc: DateTime.UtcNow.AddMinutes(-1));
        ownerAAuth.RefreshContext();
        await Assert.ThrowsAsync<PlanAccessDeniedException>(() => ownerATeam.GetOverviewAsync());

        // JSON fallback mode (no PostgresAuthSessionStore) returns safe overview without touching EF Core.
        var jsonStorage = new DataStorageService();
        jsonStorage.Users.Add(new User { Id = 1, BusinessId = 1, Username = "admin", PasswordHash = BCrypt.Net.BCrypt.HashPassword("admin"), Role = UserRole.Owner, IsActive = true });
        var jsonAuth = new AuthService(jsonStorage);
        Assert.True(jsonAuth.Login("admin", "admin"));
        var jsonTeam = new TeamService(jsonAuth, new PlanAccessService(jsonAuth));
        var jsonOverview = await jsonTeam.GetOverviewAsync();
        Assert.False(jsonOverview.IsPersistenceAvailable);
        Assert.Empty(jsonOverview.Members);
        await Assert.ThrowsAsync<InvalidOperationException>(() => jsonTeam.CreateMemberAsync("nuevo", "Secreta123", UserRole.Cashier));
    }
}
