using System.Data.Common;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace GastroApp.Tests;

public class DatabaseOutageTests
{
    private sealed class Outage : DbConnectionInterceptor
    {
        public bool IsActive { get; set; }

        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            IsActive ? throw new NpgsqlException("se cortó", new System.Net.Sockets.SocketException()) : result;

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            new(ConnectionOpening(connection, eventData, result));
    }

    [PostgresFact]
    public async Task AChangeDuringAnOutage_IsToldAsPending_AndStoredOnceWhenTheDatabaseReturns()
    {
        DataStorageService.StoreRetryInterval = TimeSpan.FromMilliseconds(100);
        var outage = new Outage();
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync(outage);
        var storage = database.Reload();
        storage.Suppliers.Add(new Supplier { Id = 900, Name = "Molino" });

        outage.IsActive = true;
        var pending = Assert.Throws<DatabaseUnavailableException>(storage.SaveToFile);
        Assert.Contains("se va a guardar solo", pending.Message);
        Assert.True(DatabaseFailure.IsCauseOf(pending));
        await using (var db = database.CreateDbContext())
            Assert.Equal(DatabaseUnavailableException.TryAgain, Assert.Throws<DatabaseUnavailableException>(() => db.Suppliers.Count()).Message);
        await Task.Delay(300);

        outage.IsActive = false;
        for (var i = 0; i < 100 && database.Reload().Suppliers.All(s => s.Name != "Molino"); i++) await Task.Delay(100);
        Assert.Single(database.Reload().Suppliers, s => s.Name == "Molino");
    }

    [PostgresFact]
    public async Task WhoeverWasWorking_KeepsTheSessionDuringAnOutage_AndNobodyNewGetsIn()
    {
        var outage = new Outage();
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync(outage);
        var sessions = new PostgresAuthSessionStore(database, new TenantUserService(database));
        AuthService NewCircuit() => new(DataStorageService.CreatePostgresBacked(), sessions);
        var auth = NewCircuit();
        Assert.True(auth.Login("principal", "admin", "admin"));
        Assert.True(auth.IsAuthenticated);

        outage.IsActive = true;
        await Task.Delay(AuthService.RemoteContextCacheDuration + TimeSpan.FromMilliseconds(200));
        Assert.True(auth.IsAuthenticated);
        Assert.Throws<DatabaseUnavailableException>(() => NewCircuit().Login("principal", "admin", "admin"));

        // Once the database is back, a revoked session is noticed again.
        outage.IsActive = false;
        sessions.RevokeSession(auth.CurrentSessionId!.Value, "prueba");
        await Task.Delay(AuthService.RemoteContextCacheDuration + TimeSpan.FromMilliseconds(200));
        Assert.False(auth.IsAuthenticated);
    }
}
