using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class TenantUserServiceTests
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

    private static async Task<(SqliteConnection Connection, IDbContextFactory<GastroDbContext> Factory, TenantService Tenants, TenantUserService Users)> CreateAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new SqliteDbContextFactory(connection);
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        return (connection, factory, new TenantService(factory), new TenantUserService(factory));
    }

    [Fact]
    public async Task EnsureDefaultOwnerAsync_CreatesOwnerIdempotently()
    {
        var (connection, factory, tenants, users) = await CreateAsync();
        await using var _ = connection;

        var biz = await tenants.EnsureDefaultBusinessAsync();
        var first = await users.EnsureDefaultOwnerAsync(biz.Id);
        var second = await users.EnsureDefaultOwnerAsync(biz.Id);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal("admin", first.Username);
        Assert.Equal(UserRole.Owner, first.Role);
        Assert.True(first.IsActive);
        Assert.True(BCrypt.Net.BCrypt.Verify("admin", first.PasswordHash));

        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(1, await db.Users.CountAsync(u => u.BusinessId == biz.Id));
    }

    [Fact]
    public async Task CreateUserAsync_EnforcesRoleHierarchy_BranchOwnership_AndValidation()
    {
        var (connection, _, tenants, users) = await CreateAsync();
        await using var _ = connection;

        var b1 = await tenants.CreateBusinessAsync("bodega-uno", "Bodega Uno");
        var b2 = await tenants.CreateBusinessAsync("bodega-dos", "Bodega Dos");
        var owner = await users.EnsureDefaultOwnerAsync(b1.Id);
        var b1Branch = (await tenants.GetBranchesAsync(b1.Id)).Single();
        var b2Branch = (await tenants.GetBranchesAsync(b2.Id)).Single();

        var manager = await users.CreateUserAsync(
            b1.Id, "encargado1", "Clave123!", UserRole.Manager, "Encargado Uno", b1Branch.Id, "1234", owner);
        Assert.Equal(UserRole.Manager, manager.Role);
        Assert.Equal(b1Branch.Id, manager.DefaultBranchId);
        Assert.NotNull(manager.PinHash);
        Assert.True(BCrypt.Net.BCrypt.Verify("1234", manager.PinHash!));

        // Manager can create operational staff.
        var waiter = await users.CreateUserAsync(
            b1.Id, "mozo1", "Clave123!", UserRole.Waiter, "Mozo Uno", b1Branch.Id, "5678", manager);
        Assert.Equal(UserRole.Waiter, waiter.Role);

        // Manager cannot create Owner or Admin.
        var escEx = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            users.CreateUserAsync(b1.Id, "otroadmin", "Clave123!", UserRole.Owner, actor: manager));
        Assert.Equal("Solo el dueño puede gestionar cuentas de dueño o administrador.", escEx.Message);

        // Waiter cannot manage team.
        var teamEx = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            users.CreateUserAsync(b1.Id, "cajero1", "Clave123!", UserRole.Cashier, actor: waiter));
        Assert.Equal("No tenés permisos para gestionar el equipo.", teamEx.Message);

        // Cross-business branch rejected.
        var branchEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            users.CreateUserAsync(b1.Id, "cajero1", "Clave123!", UserRole.Cashier, defaultBranchId: b2Branch.Id, actor: owner));
        Assert.Equal("La sucursal seleccionada no pertenece a este negocio.", branchEx.Message);

        // Invalid username, short password, invalid PIN, duplicate username.
        var userEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            users.CreateUserAsync(b1.Id, "con espacio", "Clave123!", UserRole.Cashier, actor: owner));
        Assert.Equal("Ingresá un nombre de usuario válido (2 a 64 caracteres, sin espacios).", userEx.Message);

        var passEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            users.CreateUserAsync(b1.Id, "cajero1", "123", UserRole.Cashier, actor: owner));
        Assert.Equal("La contraseña debe tener al menos 6 caracteres.", passEx.Message);

        var pinEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            users.CreateUserAsync(b1.Id, "cajero1", "Clave123!", UserRole.Cashier, pin: "12a4", actor: owner));
        Assert.Equal("El PIN debe tener entre 4 y 6 dígitos numéricos.", pinEx.Message);

        var dupEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            users.CreateUserAsync(b1.Id, "MOZO1", "Clave123!", UserRole.Waiter, actor: owner));
        Assert.Equal("Ya existe un usuario con ese nombre en este negocio.", dupEx.Message);

        // Same username allowed in business 2.
        var b2Owner = await users.EnsureDefaultOwnerAsync(b2.Id);
        var b2Mozo = await users.CreateUserAsync(b2.Id, "mozo1", "Clave123!", UserRole.Waiter, actor: b2Owner);
        Assert.Equal(b2.Id, b2Mozo.BusinessId);
    }

    [Fact]
    public async Task SetUserActiveAndChangeRole_ProtectLastOwner_AndRevokeSessionsOnDeactivation()
    {
        var (connection, factory, tenants, users) = await CreateAsync();
        await using var _ = connection;

        var biz = await tenants.CreateBusinessAsync("cafe-norte", "Café Norte");
        var owner = await users.EnsureDefaultOwnerAsync(biz.Id);
        var cashier = await users.CreateUserAsync(biz.Id, "caja1", "Clave123!", UserRole.Cashier, actor: owner);

        // Cannot deactivate self or last active owner.
        var selfEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            users.SetUserActiveAsync(biz.Id, owner.Id, false, owner));
        Assert.Equal("No podés desactivar tu propio usuario.", selfEx.Message);

        var lastOwnerEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            users.ChangeRoleAsync(biz.Id, owner.Id, UserRole.Cashier, owner));
        Assert.Equal("El negocio debe conservar al menos un dueño activo.", lastOwnerEx.Message);

        // Issue a session for cashier, then deactivate cashier -> session must be revoked atomically.
        var store = new PostgresAuthSessionStore(factory, users);
        var issued = await store.AuthenticateAsync("cafe-norte", "caja1", "Clave123!", "Tablet Caja");
        Assert.NotNull(issued);

        await users.SetUserActiveAsync(biz.Id, cashier.Id, false, owner);

        await using var db = await factory.CreateDbContextAsync();
        var storedUser = await db.Users.SingleAsync(u => u.Id == cashier.Id);
        Assert.False(storedUser.IsActive);

        var storedSession = await db.UserSessions.SingleAsync(s => s.Id == issued!.SessionId);
        Assert.NotNull(storedSession.RevokedAtUtc);
        Assert.DoesNotContain(issued.RawToken, storedSession.TokenHash, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(64, storedSession.TokenHash.Length);
    }
}
