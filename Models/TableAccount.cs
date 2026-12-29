using System.Text.Json.Serialization;

namespace GastroApp.Models;

/// <summary>
/// What a table (or a name, when there is no table) ordered and has to pay. It lives only in PostgreSQL, like the
/// orders. What was paid is never stored here: it comes from the sales, so cancelling one leaves its lines unpaid again.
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

    public static string KeyOf(string name) => name.Trim().ToUpperInvariant();
}

/// <summary>An account with its orders and the units of each order line that were already charged.</summary>
public sealed record AccountView(TableAccount Account, IReadOnlyList<Order> Orders, IReadOnlyDictionary<int, int> PaidUnits)
{
    public IEnumerable<OrderLine> Lines => Orders.Where(o => o.CancelledAtUtc == null).SelectMany(o => o.Lines);
    public decimal Total => Lines.Sum(l => l.UnitPrice * l.Quantity);
    public decimal Due => Lines.Sum(l => l.UnitPrice * Unpaid(l));
    public bool HasUnpaidLines => Lines.Any(l => Unpaid(l) > 0);
    public int Unpaid(OrderLine line) => Math.Max(0, line.Quantity - PaidUnits.GetValueOrDefault(line.Id));
}

/// <summary>The dining room as the waiters and the cashier see it.</summary>
/// <param name="Unassigned">Orders that arrived after their account was closed; somebody has to decide.</param>
public sealed record SalonView(IReadOnlyList<DiningSector> Sectors, IReadOnlyList<AccountView> Accounts, IReadOnlyList<Order> Unassigned);
