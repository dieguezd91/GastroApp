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

    /// <summary>Discount of everything the account still owes. It stays until somebody changes it.</summary>
    public DiscountType DiscountType { get; set; }
    /// <summary>A percentage, or an amount that includes what the sales of the account already took of it.</summary>
    public decimal DiscountValue { get; set; }
    /// <summary>Who can allow any discount and allowed this one, so charging it in parts asks for the PIN once.</summary>
    public int? DiscountAuthorizedByUserId { get; set; }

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

    /// <summary>How people call it: tables are usually named with just a number.</summary>
    public static string DisplayName(string name) => name.Length > 0 && name.All(char.IsAsciiDigit) ? $"Mesa {name}" : name;

    public static string KeyOf(string name) => name.Trim().ToUpperInvariant();
}

/// <summary>An account with its orders and the units of each order line that were already charged.</summary>
/// <param name="Payments">Payments on account that no sale took yet.</param>
/// <param name="FixedDiscountTaken">Fixed discounts of the sales of the account that were not cancelled.</param>
public sealed record AccountView(TableAccount Account, IReadOnlyList<Order> Orders, IReadOnlyDictionary<int, int> PaidUnits,
    IReadOnlyList<AccountPayment> Payments, decimal FixedDiscountTaken = 0m)
{
    public IEnumerable<Order> ActiveOrders => Orders.Where(o => o.CancelledAtUtc == null);
    /// <summary>The one people call it by. The others to pick up or deliver are products added to it.</summary>
    public Order? Main => ActiveOrders.FirstOrDefault() ?? Orders.FirstOrDefault();
    public IEnumerable<OrderLine> Lines => ActiveOrders.SelectMany(o => o.Lines);
    /// <summary>How far the kitchen is with all of it.</summary>
    public OrderStatus Preparation => Order.PreparationOf(Lines);
    public decimal Total => Lines.Sum(l => l.UnitPrice * l.ActiveQuantity);
    public decimal PaidOnAccount => Payments.Sum(p => p.Amount);
    /// <summary>What was not charged yet, before the discount.</summary>
    public decimal UnpaidSubtotal => Lines.Sum(l => l.UnitPrice * Unpaid(l));
    /// <summary>With the discount. Negative when something was removed, or discounted, after paying it on account.</summary>
    public decimal Due
    {
        get
        {
            var subtotal = UnpaidSubtotal;
            var (type, value) = DiscountFor(subtotal);
            return subtotal - DiscountCalculation.Calculate(subtotal, type, value) - PaidOnAccount;
        }
    }
    /// <summary>What would be owed after adding those lines: the discount of the account applies to them too.</summary>
    public decimal DueWith(IEnumerable<OrderLine> added) => (this with { Orders = [.. Orders, new Order { Lines = added.ToList() }] }).Due;
    public bool HasUnpaidLines => Lines.Any(l => Unpaid(l) > 0);
    public bool IsSettled => !HasUnpaidLines && Payments.Count == 0;
    public DateTime? PromisedAtUtc => Main?.PromisedAtUtc;
    public string? PromisedText => Main?.PromisedText;
    /// <summary>For another day, and the kitchen does not have it yet.</summary>
    public bool IsScheduled => Orders.Any(o => o.CancelledAtUtc == null && o.IsScheduled);
    /// <summary>Every order was cancelled and there is no money to give back.</summary>
    public bool IsVoid => Orders.All(o => o.CancelledAtUtc != null) && Payments.Count == 0;

    /// <summary>
    /// The discount of a sale that charges <paramref name="subtotal"/> of what is unpaid. A percentage is the same for
    /// everybody; a fixed amount is shared in proportion, and who pays last takes what is left of it.
    /// </summary>
    public (DiscountType Type, decimal Value) DiscountFor(decimal subtotal)
    {
        if (Account.DiscountType != DiscountType.Fixed) return (Account.DiscountType, Account.DiscountValue);
        var unpaid = UnpaidSubtotal;
        var left = Math.Min(Account.DiscountValue - FixedDiscountTaken, unpaid);
        if (left <= 0m || subtotal <= 0m) return (DiscountType.None, 0m);
        var share = subtotal >= unpaid ? left : Math.Round(left * subtotal / unpaid, 2, MidpointRounding.ToZero);
        return share > 0m ? (DiscountType.Fixed, share) : (DiscountType.None, 0m);
    }

    public int Unpaid(OrderLine line) => Math.Max(0, line.ActiveQuantity - PaidUnits.GetValueOrDefault(line.Id));
}

/// <summary>The dining room as the waiters and the cashier see it.</summary>
/// <param name="Unassigned">Orders that arrived after their account was closed; somebody has to decide.</param>
public sealed record SalonView(IReadOnlyList<DiningSector> Sectors, IReadOnlyList<AccountView> Accounts, IReadOnlyList<Order> Unassigned,
    IReadOnlyList<WaiterTips> Tips);

/// <summary>Tips of the business day that were charged by card or transfer, so the business owes them to the waiter.</summary>
public sealed record WaiterTips(string Waiter, decimal Amount);
