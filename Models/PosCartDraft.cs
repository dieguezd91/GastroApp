using System.Text.Json.Serialization;

namespace GastroApp.Models;

public enum PosCartStatus
{
    Active = 0,
    Suspended = 1
}

/// <summary>Server-persisted active or suspended POS cart draft scoped by tenant, branch, operator, and collection point.</summary>
public class PosCartDraft : IBranchScoped
{
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; } = 1;

    [JsonIgnore]
    public int BranchId { get; set; } = 1;

    public int OwnerUserId { get; set; }
    public string OwnerUsername { get; set; } = string.Empty;
    /// <summary>Collection point where the cart is being charged: an operator has one active cart per point.</summary>
    public string CashPoint { get; set; } = CashRegister.DefaultPointName;
    public PosCartStatus Status { get; set; } = PosCartStatus.Active;
    public Guid ClientOperationId { get; set; }
    public string? Label { get; set; }
    public DiscountType DiscountType { get; set; } = DiscountType.None;
    public decimal DiscountValue { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<PosCartDraftLine> Lines { get; set; } = new();

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }
}

public class PosCartDraftLine
{
    public int Id { get; set; }
    public int PosCartDraftId { get; set; }
    public int LineIndex { get; set; }
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public int Quantity { get; set; }
    public string? Notes { get; set; }
    public string? SelectedOptionsSummary { get; set; }
    public DiscountType DiscountType { get; set; } = DiscountType.None;
    public decimal DiscountValue { get; set; }
}
