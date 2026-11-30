using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GastroApp.Tests;

public class DatabaseInitializerTests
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

    [Fact]
    public async Task AddGastroPersistence_BuildsWithoutConnectionString_AndInitializerSkipsCleanly()
    {
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<DataStorageService>();
        services.AddSingleton<UserService>();
        services.AddGastroPersistence(config);

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        Assert.NotNull(provider.GetRequiredService<IDbContextFactory<GastroDbContext>>());
        Assert.NotNull(provider.GetRequiredService<TenantService>());

        var initialized = await DatabaseInitializer.InitializeIfConfiguredAsync(
            provider,
            config,
            NullLogger.Instance);

        Assert.False(initialized);
    }

    [Fact]
    public async Task InitializeIfConfiguredAsync_MigratesAndSeedsDefaultBusiness_Idempotently()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Database=gastroapp_test;Username=postgres"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<GastroDbContext>>(new SqliteDbContextFactory(connection));
        services.AddSingleton<TenantService>();
        services.AddSingleton<TenantUserService>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var first = await DatabaseInitializer.InitializeIfConfiguredAsync(
            provider,
            config,
            NullLogger.Instance,
            TaxCondition.ResponsableInscripto);

        var second = await DatabaseInitializer.InitializeIfConfiguredAsync(
            provider,
            config,
            NullLogger.Instance,
            TaxCondition.Exento);

        Assert.True(first);
        Assert.True(second);

        var factory = provider.GetRequiredService<IDbContextFactory<GastroDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var business = Assert.Single(await db.Businesses.Include(b => b.Branches).ToListAsync());
        Assert.Equal("principal", business.Slug);
        Assert.Equal(TaxCondition.ResponsableInscripto, business.TaxCondition);
        var branch = Assert.Single(business.Branches);
        Assert.Equal("principal", branch.Code);
        Assert.True(branch.IsMain);

        var owner = Assert.Single(await db.Users.ToListAsync());
        Assert.Equal("admin", owner.Username);
        Assert.Equal(UserRole.Owner, owner.Role);
    }
}
