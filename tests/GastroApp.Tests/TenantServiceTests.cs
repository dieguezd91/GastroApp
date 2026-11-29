using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class TenantServiceTests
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

    private static async Task<(SqliteConnection Connection, TenantService Service, IDbContextFactory<GastroDbContext> Factory)> CreateServiceAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var factory = new SqliteDbContextFactory(connection);
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        return (connection, new TenantService(factory), factory);
    }

    [Fact]
    public async Task CreateBusinessAsync_CreatesBusinessAndMainBranchAtomically()
    {
        var (connection, service, factory) = await CreateServiceAsync();
        await using var _ = connection;

        var business = await service.CreateBusinessAsync(
            slug: "  Mi-Bar-1  ",
            name: "  Bar Central  ",
            taxCondition: TaxCondition.ResponsableInscripto,
            cuit: " 30-71234567-1 ",
            mainBranchAddress: "  Av. Corrientes 100  ");

        Assert.Equal("mi-bar-1", business.Slug);
        Assert.Equal("Bar Central", business.Name);
        Assert.Equal(TaxCondition.ResponsableInscripto, business.TaxCondition);
        Assert.Equal("30712345671", business.Cuit);
        Assert.True(business.IsActive);

        await using var db = await factory.CreateDbContextAsync();
        var branches = await db.Branches.Where(b => b.BusinessId == business.Id).ToListAsync();
        var main = Assert.Single(branches);
        Assert.Equal("principal", main.Code);
        Assert.Equal("Casa central", main.Name);
        Assert.Equal("Av. Corrientes 100", main.Address);
        Assert.True(main.IsMain);
        Assert.True(main.IsActive);
    }

    [Fact]
    public async Task CreateBusinessAsync_RejectsDuplicateSlug_AndLeavesDatabaseUnchanged()
    {
        var (connection, service, factory) = await CreateServiceAsync();
        await using var _ = connection;

        await service.CreateBusinessAsync("mi-bar", "Mi Bar");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateBusinessAsync("  MI-BAR ", "Otro Bar"));

        Assert.Equal("Ya existe un negocio con ese identificador.", ex.Message);

        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(1, await db.Businesses.CountAsync());
        Assert.Equal(1, await db.Branches.CountAsync());
    }

    [Fact]
    public async Task CreateBusinessAsync_AbortsAtomically_WhenBranchAddressInvalid()
    {
        var (connection, service, factory) = await CreateServiceAsync();
        await using var _ = connection;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateBusinessAsync("mi-bar", "Mi Bar", mainBranchAddress: new string('a', 251)));

        Assert.Equal("La dirección de la sucursal no puede superar los 250 caracteres.", ex.Message);

        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(0, await db.Businesses.CountAsync());
        Assert.Equal(0, await db.Branches.CountAsync());
    }

    [Fact]
    public async Task EnsureDefaultBusinessAsync_IsIdempotent_AndPreservesLegacyTaxConditionOnCreation()
    {
        var (connection, service, factory) = await CreateServiceAsync();
        await using var _ = connection;

        var first = await service.EnsureDefaultBusinessAsync(TaxCondition.Monotributista);
        var second = await service.EnsureDefaultBusinessAsync(TaxCondition.Exento);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal("principal", first.Slug);
        Assert.Equal("Mi emprendimiento", first.Name);
        Assert.Equal(TaxCondition.Monotributista, second.TaxCondition);

        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(1, await db.Businesses.CountAsync());
        var branch = Assert.Single(await db.Branches.ToListAsync());
        Assert.Equal("principal", branch.Code);
        Assert.Equal("Casa central", branch.Name);
        Assert.True(branch.IsMain);
    }

    [Fact]
    public async Task AddBranchAsync_CreatesSecondaryBranch_AndEnforcesUniqueness()
    {
        var (connection, service, _) = await CreateServiceAsync();
        await using var _ = connection;

        var b1 = await service.CreateBusinessAsync("local-uno", "Local Uno");
        var b2 = await service.CreateBusinessAsync("local-dos", "Local Dos");

        var palermo1 = await service.AddBranchAsync(b1.Id, "  Palermo  ", "  Sucursal Palermo  ", " Honduras 4500 ");
        Assert.False(palermo1.IsMain);
        Assert.Equal("palermo", palermo1.Code);
        Assert.Equal("Sucursal Palermo", palermo1.Name);
        Assert.Equal("Honduras 4500", palermo1.Address);

        var palermo2 = await service.AddBranchAsync(b2.Id, "palermo", "Palermo Dos");
        Assert.Equal(b2.Id, palermo2.BusinessId);

        var dupEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AddBranchAsync(b1.Id, "PALERMO", "Duplicada"));
        Assert.Equal("Ya existe una sucursal con ese código en este negocio.", dupEx.Message);

        var missingEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AddBranchAsync(9999, "centro", "Centro"));
        Assert.Equal("El negocio no existe.", missingEx.Message);
    }
}
