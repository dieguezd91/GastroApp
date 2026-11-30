using System.Globalization;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace GastroApp.Data;

/// <summary>Resolves and normalizes PostgreSQL connection strings from configuration or DATABASE_URL without leaking secrets.</summary>
public static class PostgresConnectionResolver
{
    public const string InvalidConnectionMessage = "La cadena de conexión de PostgreSQL no es válida.";
    public const string MissingConnectionMessage = "No se configuró la conexión a PostgreSQL (ConnectionStrings:Default o DATABASE_URL).";

    public static bool IsConfigured(IConfiguration configuration)
        => !string.IsNullOrWhiteSpace(GetRawConnectionValue(configuration));

    public static string? ResolveConnectionString(IConfiguration configuration)
    {
        var raw = GetRawConnectionValue(configuration);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return NormalizeConnectionString(raw);
    }

    public static string RequireConnectionString(IConfiguration configuration)
        => ResolveConnectionString(configuration)
           ?? throw new InvalidOperationException(MissingConnectionMessage);

    private static string? GetRawConnectionValue(IConfiguration configuration)
    {
        var defaultConnection = configuration.GetConnectionString("Default");
        if (!string.IsNullOrWhiteSpace(defaultConnection))
        {
            return defaultConnection.Trim();
        }

        var databaseUrl = configuration["DATABASE_URL"];
        return string.IsNullOrWhiteSpace(databaseUrl) ? null : databaseUrl.Trim();
    }

    private static string NormalizeConnectionString(string raw)
    {
        if (raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return ParseUriConnectionString(raw);
        }

        try
        {
            var builder = new NpgsqlConnectionStringBuilder(raw);
            if (string.IsNullOrWhiteSpace(builder.Host) || string.IsNullOrWhiteSpace(builder.Database))
            {
                throw new InvalidOperationException(InvalidConnectionMessage);
            }

            return builder.ConnectionString;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException(InvalidConnectionMessage);
        }
    }

    private static string ParseUriConnectionString(string raw)
    {
        try
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            {
                throw new InvalidOperationException(InvalidConnectionMessage);
            }

            var database = uri.AbsolutePath.Trim('/');
            if (string.IsNullOrWhiteSpace(database) || database.Contains('/'))
            {
                throw new InvalidOperationException(InvalidConnectionMessage);
            }

            var builder = new NpgsqlConnectionStringBuilder
            {
                Host = uri.Host,
                Port = uri.IsDefaultPort ? 5432 : uri.Port,
                Database = Uri.UnescapeDataString(database)
            };

            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                var separatorIndex = uri.UserInfo.IndexOf(':');
                if (separatorIndex >= 0)
                {
                    builder.Username = Uri.UnescapeDataString(uri.UserInfo[..separatorIndex]);
                    builder.Password = Uri.UnescapeDataString(uri.UserInfo[(separatorIndex + 1)..]);
                }
                else
                {
                    builder.Username = Uri.UnescapeDataString(uri.UserInfo);
                }
            }

            ApplyQueryOptions(uri.Query, builder);
            return builder.ConnectionString;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException(InvalidConnectionMessage);
        }
    }

    private static void ApplyQueryOptions(string query, NpgsqlConnectionStringBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return;
        }

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0]).Trim();
            var value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]).Trim() : string.Empty;

            if (key.Equals("sslmode", StringComparison.OrdinalIgnoreCase))
            {
                var normalizedSsl = value.Replace("-", string.Empty, StringComparison.Ordinal);
                if (!Enum.TryParse<SslMode>(normalizedSsl, ignoreCase: true, out var sslMode))
                {
                    throw new InvalidOperationException(InvalidConnectionMessage);
                }

                builder.SslMode = sslMode;
                continue;
            }

            if (key.Equals("channel_binding", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("channelbinding", StringComparison.OrdinalIgnoreCase))
            {
                if (!Enum.TryParse<ChannelBinding>(value, ignoreCase: true, out var channelBinding))
                {
                    throw new InvalidOperationException(InvalidConnectionMessage);
                }

                builder.ChannelBinding = channelBinding;
                continue;
            }

            if (key.Equals("connect_timeout", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout) || timeout < 0)
                {
                    throw new InvalidOperationException(InvalidConnectionMessage);
                }

                builder.Timeout = timeout;
                continue;
            }

            if (key.Equals("application_name", StringComparison.OrdinalIgnoreCase))
            {
                builder.ApplicationName = value;
                continue;
            }

            if (key.Equals("options", StringComparison.OrdinalIgnoreCase))
            {
                builder.Options = value;
                continue;
            }

            builder[key] = value;
        }
    }
}
