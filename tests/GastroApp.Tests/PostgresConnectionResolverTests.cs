using GastroApp.Data;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace GastroApp.Tests;

public class PostgresConnectionResolverTests
{
    [Fact]
    public void Resolve_ReturnsNull_WhenUnconfigured()
    {
        var config = new ConfigurationBuilder().Build();

        Assert.False(PostgresConnectionResolver.IsConfigured(config));
        Assert.Null(PostgresConnectionResolver.ResolveConnectionString(config));

        var ex = Assert.Throws<InvalidOperationException>(() =>
            PostgresConnectionResolver.RequireConnectionString(config));
        Assert.Equal("No se configuró la conexión a PostgreSQL (ConnectionStrings:Default o DATABASE_URL).", ex.Message);
    }

    [Fact]
    public void Resolve_ReturnsNull_WhenBlank()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "   ",
                ["DATABASE_URL"] = ""
            })
            .Build();

        Assert.False(PostgresConnectionResolver.IsConfigured(config));
        Assert.Null(PostgresConnectionResolver.ResolveConnectionString(config));
    }

    [Fact]
    public void Resolve_PrefersDefaultConnectionStringOverDatabaseUrl()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Port=5432;Database=mandil_dev;Username=postgres;Password=devpass",
                ["DATABASE_URL"] = "postgres://other:pass@other-host:5432/other_db"
            })
            .Build();

        Assert.True(PostgresConnectionResolver.IsConfigured(config));
        var resolved = PostgresConnectionResolver.RequireConnectionString(config);
        var builder = new NpgsqlConnectionStringBuilder(resolved);
        Assert.Equal("localhost", builder.Host);
        Assert.Equal("mandil_dev", builder.Database);
        Assert.Equal("postgres", builder.Username);
    }

    [Theory]
    [InlineData("postgres://appuser:s3cr3t%21@db.internal:5433/mandil_prod?sslmode=Require")]
    [InlineData("postgresql://appuser:s3cr3t%21@db.internal:5433/mandil_prod?sslmode=Require")]
    public void Resolve_ParsesPostgresUri_IncludingEncodedPasswordAndSslMode(string uri)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DATABASE_URL"] = uri
            })
            .Build();

        var resolved = PostgresConnectionResolver.RequireConnectionString(config);
        var builder = new NpgsqlConnectionStringBuilder(resolved);

        Assert.Equal("db.internal", builder.Host);
        Assert.Equal(5433, builder.Port);
        Assert.Equal("mandil_prod", builder.Database);
        Assert.Equal("appuser", builder.Username);
        Assert.Equal("s3cr3t!", builder.Password);
        Assert.Equal(SslMode.Require, builder.SslMode);
    }

    [Theory]
    [InlineData(
        "postgresql://neondb_owner:s3cr3t@ep-cool-sky-123456-pooler.sa-east-1.aws.neon.tech/neondb?sslmode=require&channel_binding=require",
        SslMode.Require,
        ChannelBinding.Require,
        null,
        null)]
    [InlineData(
        "postgresql://neondb_owner:s3cr3t@ep-cool-sky-123456.sa-east-1.aws.neon.tech/neondb?sslmode=verify-full&channel_binding=prefer&connect_timeout=15&application_name=mandil",
        SslMode.VerifyFull,
        ChannelBinding.Prefer,
        15,
        "mandil")]
    public void Resolve_ParsesNeonAndLibpqQueryOptions(
        string uri,
        SslMode expectedSslMode,
        ChannelBinding expectedChannelBinding,
        int? expectedTimeout,
        string? expectedApplicationName)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DATABASE_URL"] = uri
            })
            .Build();

        var resolved = PostgresConnectionResolver.RequireConnectionString(config);
        var builder = new NpgsqlConnectionStringBuilder(resolved);

        Assert.Equal(expectedSslMode, builder.SslMode);
        Assert.Equal(expectedChannelBinding, builder.ChannelBinding);
        if (expectedTimeout.HasValue)
        {
            Assert.Equal(expectedTimeout.Value, builder.Timeout);
        }
        if (expectedApplicationName is not null)
        {
            Assert.Equal(expectedApplicationName, builder.ApplicationName);
        }
    }

    [Theory]
    [InlineData("postgres://user:super-secret-password-999@:notaport/db")]
    [InlineData("postgres://user:super-secret-password-999@hostonly")]
    [InlineData("Host=localhost;InvalidOptionThatDoesNotExist=super-secret-password-999")]
    public void Resolve_ThrowsSanitizedMessage_WithoutLeakingSecrets(string invalidValue)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = invalidValue
            })
            .Build();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            PostgresConnectionResolver.RequireConnectionString(config));

        Assert.Equal("La cadena de conexión de PostgreSQL no es válida.", ex.Message);
        Assert.DoesNotContain("super-secret-password-999", ex.Message);
    }
}
