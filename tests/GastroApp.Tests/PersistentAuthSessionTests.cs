using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Tests;

public class PersistentAuthSessionTests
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

    private static DefaultHttpContext CreateRequestWithCookie(string rawToken)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{AuthEndpoints.SessionCookieName}={rawToken}";
        return context;
    }

    [Fact]
    public async Task PostgresAuthSessionStore_SurvivesCircuitReload_AndFailsClosedOnRevocation()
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
        var biz = await tenants.CreateBusinessAsync("roti-sur", "Rotisería Sur");
        var owner = await tenantUsers.EnsureDefaultOwnerAsync(biz.Id);
        await tenantUsers.CreateUserAsync(biz.Id, "cajero", "Clave123!", UserRole.Cashier, actor: owner);

        var store = new PostgresAuthSessionStore(factory, tenantUsers);
        var storage = new DataStorageService(Path.Combine(Path.GetTempPath(), $"gastro-test-{Guid.NewGuid():N}.json"));
        var userService = new UserService(storage);

        var issued = await store.AuthenticateAsync("roti-sur", "cajero", "Clave123!", "Celular");
        Assert.NotNull(issued);

        // Brand-new AuthService instance (simulating page reload / replacement circuit) hydrates from cookie.
        var accessor = new StubHttpContextAccessor { HttpContext = CreateRequestWithCookie(issued!.RawToken) };
        var reloadedAuth = new AuthService(userService, store, accessor);

        Assert.True(reloadedAuth.IsAuthenticated);
        Assert.Equal(biz.Id, reloadedAuth.CurrentBusinessId);
        Assert.Equal("cajero", reloadedAuth.CurrentUser!.Username);
        Assert.True(reloadedAuth.HasPermission(Permission.SellPos));
        Assert.False(reloadedAuth.HasPermission(Permission.ManageTeam));

        // Logout revokes the session and prevents re-hydrating from the same request cookie.
        reloadedAuth.Logout();
        Assert.False(reloadedAuth.IsAuthenticated);
        Assert.Null(reloadedAuth.CurrentUser);

        // Even another circuit carrying the revoked cookie fails closed.
        var secondReload = new AuthService(userService, store, new StubHttpContextAccessor
        {
            HttpContext = CreateRequestWithCookie(issued.RawToken)
        });
        Assert.False(secondReload.IsAuthenticated);
    }

    [Fact]
    public async Task InMemoryAuthSessionStore_SurvivesReload_AndRevokesOnPasswordChange()
    {
        var storage = new DataStorageService(Path.Combine(Path.GetTempPath(), $"gastro-test-{Guid.NewGuid():N}.json"));
        storage.Users.Clear();
        var userService = new UserService(storage);
        userService.Add(new User { Username = "mozo", PasswordHash = "Clave123!", Role = UserRole.Waiter });

        var store = new InMemoryAuthSessionStore(userService);
        var issued = await store.AuthenticateAsync(null, "mozo", "Clave123!");
        Assert.NotNull(issued);

        var accessor = new StubHttpContextAccessor { HttpContext = CreateRequestWithCookie(issued!.RawToken) };
        var reloadedAuth = new AuthService(userService, store, accessor);
        Assert.True(reloadedAuth.IsAuthenticated);
        Assert.True(reloadedAuth.HasPermission(Permission.TakeTableOrders));
        Assert.False(reloadedAuth.HasPermission(Permission.SellPos));

        // Changing password hash invalidates the live session on next check.
        var stored = userService.GetByUsername("mozo")!;
        stored.PasswordHash = BCrypt.Net.BCrypt.HashPassword("OtraClave123!");
        Assert.False(reloadedAuth.IsAuthenticated);
    }

    [Fact]
    public async Task AuthEndpoints_EnforceCsrfHeader_IssueHttpOnlyCookie_AndRevokeOnLogout()
    {
        var storage = new DataStorageService(Path.Combine(Path.GetTempPath(), $"gastro-test-{Guid.NewGuid():N}.json"));
        storage.Users.Clear();
        var userService = new UserService(storage);
        userService.Add(new User { Username = "admin", PasswordHash = "Clave123!", Role = UserRole.Owner });
        var store = new InMemoryAuthSessionStore(userService);

        var requestServices = new ServiceCollection().AddLogging().BuildServiceProvider();

        // Missing CSRF header -> 400 BadRequest.
        var badCtx = new DefaultHttpContext { RequestServices = requestServices };
        var badResult = await AuthEndpoints.HandleLoginAsync(
            badCtx, new AuthLoginRequest(null, "admin", "Clave123!"), store, CancellationToken.None);
        await badResult.ExecuteAsync(badCtx);
        Assert.Equal(StatusCodes.Status400BadRequest, badCtx.Response.StatusCode);

        // Wrong password -> 401 Unauthorized.
        var unauthCtx = new DefaultHttpContext { RequestServices = requestServices };
        unauthCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        var unauthResult = await AuthEndpoints.HandleLoginAsync(
            unauthCtx, new AuthLoginRequest(null, "admin", "wrong"), store, CancellationToken.None);
        await unauthResult.ExecuteAsync(unauthCtx);
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthCtx.Response.StatusCode);

        // Valid login -> 200 OK with HttpOnly SameSite=Lax cookie.
        var okCtx = new DefaultHttpContext { RequestServices = requestServices };
        okCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        var okResult = await AuthEndpoints.HandleLoginAsync(
            okCtx, new AuthLoginRequest(null, "admin", "Clave123!"), store, CancellationToken.None);
        await okResult.ExecuteAsync(okCtx);
        Assert.Equal(StatusCodes.Status200OK, okCtx.Response.StatusCode);

        var setCookie = okCtx.Response.Headers.SetCookie.ToString();
        Assert.Contains($"{AuthEndpoints.SessionCookieName}=", setCookie);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);

        // Extract raw cookie value and verify logout revokes and expires the cookie.
        var tokenPart = setCookie.Split(';')[0];
        var rawToken = Uri.UnescapeDataString(tokenPart[(AuthEndpoints.SessionCookieName.Length + 1)..]);
        Assert.NotNull(store.HydrateFromRawToken(rawToken, out _));

        var logoutCtx = new DefaultHttpContext { RequestServices = requestServices };
        logoutCtx.Request.Headers[AuthEndpoints.CsrfHeaderName] = "1";
        logoutCtx.Request.Headers.Cookie = $"{AuthEndpoints.SessionCookieName}={rawToken}";
        var logoutResult = await AuthEndpoints.HandleLogoutAsync(logoutCtx, store, CancellationToken.None);
        await logoutResult.ExecuteAsync(logoutCtx);
        Assert.Equal(StatusCodes.Status200OK, logoutCtx.Response.StatusCode);
        Assert.Null(store.HydrateFromRawToken(rawToken, out _));
    }
}
