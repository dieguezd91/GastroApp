namespace GastroApp.Models;

/// <summary>Order as the device sends it. Prices are never taken from the device.</summary>
public sealed record OrderRequest(
    Guid ClientOrderId,
    string? Reference,
    string? Notes,
    int TakenByUserId,
    // Where it was taken: it may be delivered in the session of somebody from another branch.
    int BranchId,
    // Time since it was taken, measured by the device, so a wrong clock on the phone does not matter.
    int AgeSeconds,
    bool KitchenAlreadyTold,
    IReadOnlyList<OrderLineRequest>? Lines,
    // The account the waiter saw open when it was taken; the server decides when it is not known.
    int? AccountId = null,
    int? Guests = null);

/// <summary>Who an order is for when it is not eaten here. The fee comes from the zone, never from the caller.</summary>
public sealed record DeliveryDetails(
    SalesChannel Channel,
    string? CustomerName,
    string? Phone,
    string? Address = null,
    string? AddressNotes = null,
    string? Zone = null,
    DateTime? PromisedAt = null,
    PaymentMethod? ExpectedPayment = null,
    decimal? PaysWith = null,
    KitchenNotice Notice = KitchenNotice.SameDay);

/// <summary>When the kitchen gets an order for another day.</summary>
public enum KitchenNotice
{
    SameDay = 0,
    DayBefore = 1,
    Now = 2
}

/// <summary>What can be corrected in a sent order without loading it again.</summary>
public sealed record DeliveryCorrection(string? Phone, string? Address, string? AddressNotes, DateTime? PromisedAt, KitchenNotice Notice);

public sealed record OrderLineRequest(int ProductId, int Quantity, string? Notes, IReadOnlyList<OrderOptionRequest>? Options);

public sealed record OrderOptionRequest(string Group, string Option);

/// <summary>The order cannot be stored as it is; the waiter has to change it. Resending it unchanged fails again.</summary>
public sealed class OrderRejectedException(string message) : Exception(message);
