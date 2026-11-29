using GastroApp.Data;
using GastroApp.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class GastroDbContextModelTests
{
    private static async Task<(SqliteConnection Connection, GastroDbContext Context)> CreateMigratedContextAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<GastroDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        var context = new GastroDbContext(options);
        await context.Database.MigrateAsync();
        return (connection, context);
    }

    [Fact]
    public async Task InitialMigration_AppliesCleanly_AndEnforcesTenantAndBranchInvariants()
    {
        var (connection, db) = await CreateMigratedContextAsync();
        await using var _ = connection;
        await using var __ = db;

        var b1 = new Business { Slug = "cafe-uno", Name = "Café Uno", TaxCondition = TaxCondition.ResponsableInscripto, Cuit = "30712345671" };
        var b2 = new Business { Slug = "cafe-dos", Name = "Café Dos" };
        db.Businesses.AddRange(b1, b2);
        await db.SaveChangesAsync();

        var main1 = new Branch { BusinessId = b1.Id, Code = "principal", Name = "Casa central", IsMain = true };
        var sec1 = new Branch { BusinessId = b1.Id, Code = "palermo", Name = "Sucursal Palermo", IsMain = false };
        var sec2 = new Branch { BusinessId = b1.Id, Code = "belgrano", Name = "Sucursal Belgrano", IsMain = false };
        var main2 = new Branch { BusinessId = b2.Id, Code = "principal", Name = "Casa central", IsMain = true };

        Assert.IsAssignableFrom<ITenantScoped>(main1);
        db.Branches.AddRange(main1, sec1, sec2, main2);
        await db.SaveChangesAsync();

        // Duplicate business slug fails at SQL level.
        db.Businesses.Add(new Business { Slug = "cafe-uno", Name = "Otro" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // Duplicate (BusinessId, Code) fails at SQL level.
        db.Branches.Add(new Branch { BusinessId = b1.Id, Code = "palermo", Name = "Duplicada", IsMain = false });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // Second IsMain = true branch for the same business fails filtered unique index IX_Branches_BusinessId_SingleMain.
        db.Branches.Add(new Branch { BusinessId = b1.Id, Code = "otra-main", Name = "Otra principal", IsMain = true });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // Deleting a business with branches is blocked by DeleteBehavior.Restrict.
        var toDelete = await db.Businesses.SingleAsync(b => b.Id == b1.Id);
        db.Businesses.Remove(toDelete);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public void ScopedMarkerContracts_ExposeExpectedIds()
    {
        Assert.NotNull(typeof(ITenantScoped).GetProperty(nameof(ITenantScoped.BusinessId)));
        Assert.True(typeof(ITenantScoped).IsAssignableFrom(typeof(IBranchScoped)));
        Assert.NotNull(typeof(IBranchScoped).GetProperty(nameof(IBranchScoped.BranchId)));
    }
}
