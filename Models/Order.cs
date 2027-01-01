using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace GastroApp.Models;

/// <summary>Progress of an order, apart from whether it was charged.</summary>
public enum OrderStatus
{
    Received = 0,
    InPreparation = 1,
    Ready = 2,
    Delivered = 3,
    Cancelled = 4
}

public enum PreparationStatus
{
    Received = 0,
    InPreparation = 1,
    Ready = 2,
    /// <summary>The kitchen saw that the order was cancelled.</summary>
    CancellationSeen = 3
}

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

    /// <summary>What people call the order by. Starts again at 1 every business day.</summary>
    public int Number { get; set; }
    public DateOnly BusinessDay { get; set; }

    /// <summary>
    /// Number of the order to pick up or deliver that these products were added to. It is not stored: the kitchen and
    /// the active orders fill it when they read it.
    /// </summary>
    [JsonIgnore, NotMapped]
    public int? AddedToNumber { get; set; }
    public SalesChannel Channel { get; set; } = SalesChannel.Salon;

    /// <summary>The sale that was already charged, when the order comes from the point of sale.</summary>
    public int? SaleId { get; set; }

    /// <summary>The account that pays it. Null when it comes from the point of sale or its account was already closed.</summary>
    public int? AccountId { get; set; }

    /// <summary>When its ingredients were discounted, or given back after cancelling it. Null while that is pending.</summary>
    [JsonIgnore]
    public DateTime? StockSettledAtUtc { get; set; }

    /// <summary>Table or name the waiter uses to recognize the order.</summary>
    public string Reference { get; set; } = string.Empty;
    public string? Notes { get; set; }

    public int TakenByUserId { get; set; }
    public string TakenByUsername { get; set; } = string.Empty;
    /// <summary>Whose session delivered it: another waiter may be using the device when the connection returns.</summary>
    public int SentByUserId { get; set; }
    public DateTime TakenAtUtc { get; set; }
    public DateTime ReceivedAtUtc { get; set; }

    /// <summary>When the customer expects it. Only to pick up or deliver.</summary>
    public DateTime? PromisedAtUtc { get; set; }

    /// <summary>
    /// When the kitchen gets an order taken for another day; its stock leaves and its number counts then. Null when it
    /// was sent at once.
    /// </summary>
    public DateTime? ReleaseAtUtc { get; set; }

    [JsonIgnore]
    public bool IsScheduled => ReleaseAtUtc > DateTime.UtcNow;

    /// <summary>"Para las 21:30", or with its date when it is not for the day the kitchen gets it.</summary>
    [JsonIgnore]
    public string? PromisedText => PromisedAtUtc is not { } promised ? null
        : BusinessClock.FromUtc(promised) is var local && DateOnly.FromDateTime(local) == BusinessDay && !IsScheduled
            ? $"Para las {local:HH:mm}"
            : $"Para el {local:dd'/'MM} a las {local:HH:mm}";

    /// <summary>The waiter already told the kitchen by word during an outage, so it must not be prepared again.</summary>
    public bool KitchenAlreadyTold { get; set; }
    /// <summary>Why somebody has to check the order: it was served during an outage and the catalog no longer matches.</summary>
    public string? ReviewReason { get; set; }
    /// <summary>Without what was removed.</summary>
    public decimal Total { get; set; }
    public List<OrderLine> Lines { get; set; } = new();

    public DateTime? DeliveredAtUtc { get; set; }
    public DateTime? CancelledAtUtc { get; set; }
    public int? CancelledByUserId { get; set; }

    [JsonIgnore]
    public OrderStatus Status
    {
        get
        {
            if (CancelledAtUtc != null) return OrderStatus.Cancelled;
            if (DeliveredAtUtc != null) return OrderStatus.Delivered;
            // Prepared from what the waiter said, so the screen of the kitchen does not track it.
            if (KitchenAlreadyTold) return OrderStatus.Received;
            return PreparationOf(Lines);
        }
    }

    /// <summary>How far the kitchen is with those lines. What nobody prepares does not count.</summary>
    public static OrderStatus PreparationOf(IEnumerable<OrderLine> lines)
    {
        var prepared = lines.Where(l => l.PreparationArea != null && l.ActiveQuantity > 0).ToList();
        if (prepared.All(l => l.Status == PreparationStatus.Ready)) return OrderStatus.Ready;
        return prepared.Any(l => l.Status != PreparationStatus.Received) ? OrderStatus.InPreparation : OrderStatus.Received;
    }

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }
}

public class OrderLine
{
    /// <summary>Why units of a sent order are removed, as offered on the screens.</summary>
    public static readonly IReadOnlyList<string> RemovalReasons =
        ["Error al cargar el pedido", "El cliente se arrepintió", "No hay más", "Demora", "Mal preparado", "Otro"];

    public int Id { get; set; }
    public int OrderId { get; set; }
    public int LineIndex { get; set; }
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    /// <summary>What was sent; it never changes.</summary>
    public int Quantity { get; set; }
    /// <summary>Units removed afterwards.</summary>
    public int RemovedQuantity { get; set; }
    /// <summary>Removed units the kitchen already saw.</summary>
    public int RemovedSeenQuantity { get; set; }
    public string? RemovalReason { get; set; }
    public int? RemovedByUserId { get; set; }

    [JsonIgnore]
    public int ActiveQuantity => Quantity - RemovedQuantity;
    public string? OptionsSummary { get; set; }
    public string? Notes { get; set; }
    /// <summary>Where it is prepared; null when nobody has to prepare it.</summary>
    public string? PreparationArea { get; set; }
    public PreparationStatus Status { get; set; }
    public DateTime? ReadyAtUtc { get; set; }
}
