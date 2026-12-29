using System.Text.Json.Serialization;

namespace GastroApp.Models;

/// <summary>An order taken by a waiter. It lives only in PostgreSQL, outside the in-memory workspace.</summary>
public class Order : IBranchScoped
{
    public const int MaxReferenceLength = 40;
    public const int MaxNotesLength = 200;

    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; }

    [JsonIgnore]
    public int BranchId { get; set; }

    /// <summary>Created on the device; resending the same order never stores it twice.</summary>
    public Guid ClientOrderId { get; set; }
    public string PayloadHash { get; set; } = string.Empty;

    /// <summary>Table or name the waiter uses to recognize the order.</summary>
    public string Reference { get; set; } = string.Empty;
    public string? Notes { get; set; }

    public int TakenByUserId { get; set; }
    public string TakenByUsername { get; set; } = string.Empty;
    /// <summary>Whose session delivered it: another waiter may be using the device when the connection returns.</summary>
    public int SentByUserId { get; set; }
    public DateTime TakenAtUtc { get; set; }
    public DateTime ReceivedAtUtc { get; set; }

    /// <summary>The waiter already told the kitchen by word during an outage, so it must not be prepared again.</summary>
    public bool KitchenAlreadyTold { get; set; }
    /// <summary>Why somebody has to check the order: it was served during an outage and the catalog no longer matches.</summary>
    public string? ReviewReason { get; set; }
    public decimal Total { get; set; }
    public List<OrderLine> Lines { get; set; } = new();

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }
}

public class OrderLine
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public int LineIndex { get; set; }
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public string? OptionsSummary { get; set; }
    public string? Notes { get; set; }
}
