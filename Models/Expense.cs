using System.Text.Json.Serialization;

namespace GastroApp.Models;

/// <summary>
/// Money the business spent on something that is not an ingredient: rent, wages, services. Purchases of ingredients are
/// invoices, and reach the results as the cost of what was sold. It lives only in PostgreSQL.
/// </summary>
public class Expense : IBranchScoped
{
    public const int MaxDescriptionLength = 200;

    public static readonly IReadOnlyList<string> Categories =
        ["Alquiler", "Sueldos", "Servicios", "Impuestos", "Mantenimiento", "Limpieza y descartables", "Publicidad", "Otros"];

    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; }

    [JsonIgnore]
    public int BranchId { get; set; }

    public Guid ClientOperationId { get; set; }
    public DateOnly Day { get; set; }
    public string Category { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal Amount { get; set; }
    public string Username { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    /// <summary>It is never deleted: a removed one stops counting and keeps who removed it.</summary>
    public DateTime? RemovedAtUtc { get; set; }
    public string? RemovedBy { get; set; }
}
