using GastroApp.Data;
using GastroApp.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class UserAndSessionSchemaTests
{
    private static async Task<(SqliteConnection Connection, GastroDbContext Context)> CreateMigratedContextAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<GastroDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        var db = new GastroDbContext(options);
        await db.Database.MigrateAsync();
        return (connection, db);
    }

    [Fact]
    public void NewUser_HasDeterministicDefaultCreatedAtUtc_ForJsonSerialization()
    {
        var user = new User();
        Assert.Equal(default, user.CreatedAtUtc);
        Assert.Equal(1, user.BusinessId);
        Assert.True(user.IsActive);
        Assert.IsAssignableFrom<ITenantScoped>(user);
    }

    [Fact]
    public async Task UsersAndSessionsMigration_EnforcesTenantUsernameUniqueness_TokenHashUniqueness_AndRestrictDelete()
    {
        var (connection, db) = await CreateMigratedContextAsync();
        await using var _ = connection;
        await using var __ = db;

        var b1 = new Business { Slug = "local-a", Name = "Local A" };
        var b2 = new Business { Slug = "local-b", Name = "Local B" };
        db.Businesses.AddRange(b1, b2);
        await db.SaveChangesAsync();

        var br1 = new Branch { BusinessId = b1.Id, Code = "principal", Name = "Casa central", IsMain = true };
        var br2 = new Branch { BusinessId = b2.Id, Code = "principal", Name = "Casa central", IsMain = true };
        db.Branches.AddRange(br1, br2);
        await db.SaveChangesAsync();

        var u1 = new User
        {
            BusinessId = b1.Id,
            DefaultBranchId = br1.Id,
            Username = "  Admin ",
            DisplayName = "Dueño A",
            PasswordHash = "hash-a",
            Role = UserRole.Owner
        };
        var u2 = new User
        {
            BusinessId = b2.Id,
            DefaultBranchId = br2.Id,
            Username = "admin",
            DisplayName = "Dueño B",
            PasswordHash = "hash-b",
            Role = UserRole.Owner
        };

        db.Users.AddRange(u1, u2);
        await db.SaveChangesAsync();

        Assert.Equal("admin", u1.NormalizedUsername);
        Assert.NotEqual(default, u1.CreatedAtUtc);
        Assert.Equal("admin", u2.NormalizedUsername);

        // Case-insensitive duplicate within the same business fails IX_Users_BusinessId_NormalizedUsername.
        db.Users.Add(new User
        {
            BusinessId = b1.Id,
            Username = "ADMIN",
            PasswordHash = "hash-dup",
            Role = UserRole.Cashier
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        var now = DateTime.UtcNow;
        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            BusinessId = b1.Id,
            BranchId = br1.Id,
            UserId = u1.Id,
            TokenHash = new string('a', 64),
            PasswordHashSnapshot = u1.PasswordHash,
            DeviceLabel = "POS Caja 1",
            LastSeenAtUtc = now,
            ExpiresAtUtc = now.AddDays(7)
        };
        db.UserSessions.Add(session);
        await db.SaveChangesAsync();
        Assert.NotEqual(default, session.CreatedAtUtc);
        Assert.True(session.IsValidAt(now));
        Assert.False(session.IsValidAt(now.AddDays(7)));

        // Duplicate TokenHash fails IX_UserSessions_TokenHash.
        db.UserSessions.Add(new UserSession
        {
            Id = Guid.NewGuid(),
            BusinessId = b1.Id,
            BranchId = br1.Id,
            UserId = u1.Id,
            TokenHash = new string('a', 64),
            PasswordHashSnapshot = u1.PasswordHash,
            LastSeenAtUtc = now,
            ExpiresAtUtc = now.AddDays(7)
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // DeleteBehavior.Restrict prevents deleting User while sessions exist.
        var userToDelete = await db.Users.SingleAsync(u => u.Id == u1.Id);
        db.Users.Remove(userToDelete);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}
