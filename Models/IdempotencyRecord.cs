using System.Text.Json.Serialization;

namespace GastroApp.Models;

/// <summary>Deduplicates client-initiated operations per tenant business and operation scope.</summary>
public class IdempotencyRecord : ITenantScoped
{
    public int Id { get; set; }
    public int BusinessId { get; set; }
    public int? BranchId { get; set; }
    public string OperationScope { get; set; } = string.Empty;
    public Guid ClientOperationId { get; set; }
    public string PayloadHash { get; set; } = string.Empty;
    public int ResourceId { get; set; }
    public DateTime CreatedAtUtc { get; set; }

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }
}
