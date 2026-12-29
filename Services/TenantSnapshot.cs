using System.Data.Common;
using System.IO.Compression;
using System.Text.Json;
using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace GastroApp.Services;

/// <summary>
/// Reads and writes the rows of one business in every table, as PostgreSQL writes them. The tables come from the model,
/// so a new one is included without touching this class.
/// </summary>
internal static class TenantSnapshot
{
    private const string BusinessIdColumn = "BusinessId";

    // The business itself, what only matters to the session or the device, and what the plan and the payments of the service depend on.
    private static readonly HashSet<Type> Excluded =
    [
        typeof(Business), typeof(Branch), typeof(UserSession), typeof(IdempotencyRecord), typeof(PosCartDraft), typeof(PosCartDraftLine),
        typeof(BusinessSubscription), typeof(BillingWebhookEvent), typeof(WorkspaceBackup),
        typeof(ArcaAccessTicket)
    ];

    private sealed record Table(string Name, IReadOnlyList<string> Columns, string Owned);

    public static byte[] Capture(GastroDbContext db, int businessId)
    {
        using var output = new MemoryStream();
        using (var zip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        using (var json = new Utf8JsonWriter(zip))
        {
            json.WriteStartObject();
            foreach (var table in TablesOf(db))
            {
                json.WritePropertyName(table.Name);
                json.WriteRawValue(ReadText(db, $"SELECT COALESCE(json_agg(row_to_json(t) ORDER BY t.\"Id\"), '[]')::text FROM \"{table.Name}\" t WHERE {table.Owned}", businessId));
            }
            json.WritePropertyName("Businesses");
            json.WriteRawValue(ReadText(db, "SELECT json_build_object('TaxCondition', \"TaxCondition\", 'OperationalSettingsJson', \"OperationalSettingsJson\")::text FROM \"Businesses\" WHERE \"Id\" = @business", businessId));
            json.WriteEndObject();
        }
        return output.ToArray();
    }

    /// <summary>Inserts what was captured. The rows that the business had must be gone, except for its users.</summary>
    public static void Restore(GastroDbContext db, int businessId, byte[] content)
    {
        using var zip = new GZipStream(new MemoryStream(content), CompressionMode.Decompress);
        using var document = JsonDocument.Parse(zip);
        foreach (var table in TablesOf(db))
        {
            // Tables and columns added after the copy keep their default values.
            if (!document.RootElement.TryGetProperty(table.Name, out var rows) || rows.GetArrayLength() == 0) continue;
            var stored = rows[0].EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            var columns = string.Join(", ", table.Columns.Where(stored.Contains).Select(c => $"\"{c}\""));
            var insert = $"INSERT INTO \"{table.Name}\" ({columns}) SELECT {columns} FROM json_populate_recordset(NULL::\"{table.Name}\", @rows)";
            // The users that still exist keep their current password and role.
            if (table.Name == "Users") insert += " r WHERE NOT EXISTS (SELECT 1 FROM \"Users\" u WHERE u.\"Id\" = r.\"Id\")";
            Execute(db, insert, new NpgsqlParameter("rows", NpgsqlDbType.Json) { Value = rows.GetRawText() });
        }

        var business = document.RootElement.GetProperty("Businesses");
        var settings = business.GetProperty("OperationalSettingsJson");
        var tax = business.GetProperty("TaxCondition");
        Execute(db, "UPDATE \"Businesses\" SET \"OperationalSettingsJson\" = @settings, \"TaxCondition\" = @tax WHERE \"Id\" = @business",
            new NpgsqlParameter("settings", NpgsqlDbType.Text) { Value = (object?)settings.GetString() ?? DBNull.Value },
            new NpgsqlParameter("tax", NpgsqlDbType.Integer) { Value = tax.ValueKind == JsonValueKind.Null ? DBNull.Value : tax.GetInt32() },
            new NpgsqlParameter("business", businessId));
    }

    /// <summary>Every table with rows of a business, each one after those it refers to.</summary>
    private static List<Table> TablesOf(GastroDbContext db)
    {
        var pending = db.Model.GetEntityTypes().Where(e => !Excluded.Contains(e.ClrType) && e.GetTableName() != null).ToList();
        var included = pending.ToHashSet();
        var ordered = new List<IEntityType>();
        while (pending.Count > 0)
        {
            var ready = pending.Where(e => e.GetForeignKeys().All(f => f.PrincipalEntityType == e || !included.Contains(f.PrincipalEntityType) || ordered.Contains(f.PrincipalEntityType))).ToList();
            if (ready.Count == 0) throw new InvalidOperationException($"Hay una referencia circular entre {string.Join(", ", pending.Select(e => e.GetTableName()))}.");
            ordered.AddRange(ready);
            pending.RemoveAll(ready.Contains);
        }
        return ordered.Select(e => new Table(e.GetTableName()!, e.GetProperties().Select(ColumnOf).ToList(), OwnedBy(e, "t"))).ToList();
    }

    private static string OwnedBy(IEntityType entity, string alias)
    {
        if (entity.FindProperty(BusinessIdColumn) != null) return $"{alias}.\"{BusinessIdColumn}\" = @business";
        // Some rows belong to one parent or to another, such as the ingredients of a sale or of one of its lines.
        var parents = entity.GetForeignKeys().Where(f => f.PrincipalEntityType != entity && f.DeleteBehavior == DeleteBehavior.Cascade).ToList();
        if (parents.Count == 0) throw new InvalidOperationException($"No se sabe de qué negocio son las filas de {entity.GetTableName()}.");
        var inner = alias + "p";
        return $"({string.Join(" OR ", parents.Select(f => $"EXISTS (SELECT 1 FROM \"{f.PrincipalEntityType.GetTableName()}\" {inner} WHERE {inner}.\"Id\" = {alias}.\"{ColumnOf(f.Properties[0])}\" AND {OwnedBy(f.PrincipalEntityType, inner)})"))})";
    }

    private static string ColumnOf(IProperty property) => property.GetColumnName();

    private static string ReadText(GastroDbContext db, string sql, int businessId)
    {
        using var command = Command(db, sql, new NpgsqlParameter("business", businessId));
        return (string)command.ExecuteScalar()!;
    }

    private static void Execute(GastroDbContext db, string sql, params NpgsqlParameter[] parameters)
    {
        using var command = Command(db, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static DbCommand Command(GastroDbContext db, string sql, params NpgsqlParameter[] parameters)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.Parameters.AddRange(parameters);
        return command;
    }
}
