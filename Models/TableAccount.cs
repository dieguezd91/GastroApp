using System.Text.Json.Serialization;

namespace GastroApp.Models;

/// <summary>
/// What a table (or a name, when there is no table) ordered and has to pay. An order to pick up or deliver is an account
/// too, with its customer instead of a table. It lives only in PostgreSQL, like the orders. What was paid is never stored here: it comes from the sales, so cancelling one leaves its lines unpaid again.
/// </summary>
public class TableAccount : IBranchScoped
{
    public const int MaxGuests = 999;

    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; }

    [JsonIgnore]
    public int BranchId { get; set; }

    /// <summary>Name of the table, or the reference the waiter wrote.</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>Two open accounts never share it, so every round of a table ends in the same account.</summary>
    public string NameKey { get; set; } = string.Empty;
    public int? Guests { get; set; }
    public int WaiterUserId { get; set; }
    public string WaiterUsername { get; set; } = string.Empty;
    public DateTime OpenedAtUtc { get; set; }
    public DateTime? ClosedAtUtc { get; set; }

    public SalesChannel Channel { get; set; } = SalesChannel.Salon;

    // ---- Only to pick up or deliver ----

    public int? CustomerId { get; set; }
    public string? Phone { get; set; }
    public string? Address { get; set; }
    public string? AddressNotes { get; set; }
    public string? Zone { get; set; }
    /// <summary>What the customer said; the payment is registered when it is charged.</summary>
    public PaymentMethod? ExpectedPayment { get; set; }
    /// <summary>Bill the courier has to bring change for.</summary>
    public decimal? PaysWith { get; set; }
    public string? Courier { get; set; }
    public DateTime? DispatchedAtUtc { get; set; }

    [JsonIgnore]
    public bool IsTakeaway => Channel != SalesChannel.Salon;

    /// <summary>Of an order to pick up or deliver: its name without "Envío · ".</summary>
    [JsonIgnore]
    public string CustomerName => Name[(Name.IndexOf('·') + 1)..].Trim();

    public static string KeyOf(string name) => name.Trim().ToUpperInvariant();
}

/// <summary>An account with its orders and the units of each order line that were already charged.</summary>
/// <param name="Payments">Payments on account that no sale took yet.</param>
public sealed record AccountView(TableAccount Account, IReadOnlyList<Order> Orders, IReadOnlyDictionary<int, int> PaidUnits,
    IReadOnlyList<AccountPayment> Payments)
{
    public IEnumerable<Order> ActiveOrders => Orders.Where(o => o.CancelledAtUtc == null);
    /// <summary>The one people call it by. The others to pick up or deliver are products added to it.</summary>
    public Order? Main => ActiveOrders.FirstOrDefault() ?? Orders.FirstOrDefault();
    public IEnumerable<OrderLine> Lines => ActiveOrders.SelectMany(o => o.Lines);
    /// <summary>How far the kitchen is with all of it.</summary>
    public OrderStatus Preparation => Order.PreparationOf(Lines);
    public decimal Total => Lines.Sum(l => l.UnitPrice * l.ActiveQuantity);
    public decimal PaidOnAccount => Payments.Sum(p => p.Amount);
    /// <summary>Negative when something was removed after paying it on account.</summary>
    public decimal Due => Lines.Sum(l => l.UnitPrice * Unpaid(l)) - PaidOnAccount;
    public bool HasUnpaidLines => Lines.Any(l => Unpaid(l) > 0);
    public bool IsSettled => !HasUnpaidLines && Payments.Count == 0;
    public DateTime? PromisedAtUtc => Main?.PromisedAtUtc;
    public string? PromisedText => Main?.PromisedText;
    /// <summary>For another day, and the kitchen does not have it yet.</summary>
    public bool IsScheduled => Orders.Any(o => o.CancelledAtUtc == null && o.IsScheduled);
    /// <summary>Every order was cancelled and there is no money to give back.</summary>
    public bool IsVoid => Orders.All(o => o.CancelledAtUtc != null) && Payments.Count == 0;
    public int Unpaid(OrderLine line) => Math.Max(0, line.ActiveQuantity - PaidUnits.GetValueOrDefault(line.Id));
}

/// <summary>The dining room as the waiters and the cashier see it.</summary>
/// <param name="Unassigned">Orders that arrived after their account was closed; somebody has to decide.</param>
public sealed record SalonView(IReadOnlyList<DiningSector> Sectors, IReadOnlyList<AccountView> Accounts, IReadOnlyList<Order> Unassigned,
    IReadOnlyList<WaiterTips> Tips);

/// <summary>Tips of the business day that were charged by card or transfer, so the business owes them to the waiter.</summary>
public sealed record WaiterTips(string Waiter, decimal Amount);
