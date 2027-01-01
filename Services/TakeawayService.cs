using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>
/// Orders by phone or at the counter, to pick up or deliver. Each one is an account with its customer, so it is charged,
/// changed and cancelled like the ones of the dining room.
/// </summary>
public class TakeawayService
{
    public const string FeeName = "Costo de envío";
    public const int MaxDaysAhead = 90;

    private readonly ITenantStorageAccessor _storageAccessor;
    private readonly OrderService _orders;
    private readonly AccountService _accounts;
    private readonly PostgresCustomerStore _customers;

    public TakeawayService(ITenantStorageAccessor storageAccessor, OrderService orders, AccountService accounts, PostgresCustomerStore customers)
    {
        _storageAccessor = storageAccessor;
        _orders = orders;
        _accounts = accounts;
        _customers = customers;
    }

    /// <summary>Who called, if they ordered before.</summary>
    public async Task<Customer?> FindCustomerAsync(string? phone, User? actor, CancellationToken cancellationToken = default)
    {
        var storage = _storageAccessor.GetCurrent();
        User user;
        using (storage.EnterScope()) user = storage.RequireLivePermission(actor, Permission.SellPos);
        return Customer.KeyOf(phone) is { } key ? await _customers.FindAsync(user.BusinessId, key, cancellationToken) : null;
    }

    /// <summary>Sends the order to the kitchen. Confirming it again with the same identifier stores it only once.</summary>
    public Task<Order> SubmitAsync(OrderRequest request, DeliveryDetails details, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var clean = Clean(details);
        var reference = $"{(clean.Channel == SalesChannel.Delivery ? "Envío" : "Retiro")} · {clean.CustomerName}";
        request = request with { Reference = reference, KitchenAlreadyTold = false, AgeSeconds = 0 };
        return _orders.SubmitTakeawayAsync(request, OperationFingerprint.ForDelivery(request, clean), actor, branchId, async (order, account) =>
        {
            Complete(order, account, clean);
            await LinkCustomerAsync(order, account, clean.CustomerName!, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// Adds products to an order that was already sent: the kitchen gets only what was added, for the same time. It does
    /// not pay the delivery again. Confirming it again with the same identifier stores it only once.
    /// </summary>
    /// <param name="paysWith">Bill of a customer who pays in cash, for the new total. Null when it is not known.</param>
    public Task<Order> AddProductsAsync(int accountId, OrderRequest request, decimal? paysWith, User? actor, int branchId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = request with { Reference = null, KitchenAlreadyTold = false, AgeSeconds = 0 };
        return _orders.AddToTakeawayAsync(accountId, request, OperationFingerprint.ForAddition(request, accountId, paysWith), paysWith, actor, branchId, cancellationToken);
    }

    // The order belongs to whoever has its phone; the next one starts from the same address.
    private async Task LinkCustomerAsync(Order order, TableAccount account, string name, CancellationToken cancellationToken) =>
        account.CustomerId = Customer.KeyOf(account.Phone) is not { } key ? null : await _customers.SaveAsync(new Customer
        {
            BusinessId = order.BusinessId, Name = name, Phone = account.Phone!, PhoneKey = key,
            Address = account.Address, AddressNotes = account.AddressNotes, Zone = account.Zone, LastOrderAtUtc = order.ReceivedAtUtc
        }, cancellationToken);

    private void Complete(Order order, TableAccount account, DeliveryDetails details)
    {
        (account.Channel, account.Phone, account.ExpectedPayment) = (details.Channel, details.Phone, details.ExpectedPayment);
        (account.Address, account.AddressNotes, account.Zone) = (details.Address, details.AddressNotes, details.Zone);
        Schedule(order, details.PromisedAt, details.Notice);
        if (details.Channel == SalesChannel.Delivery && FeeFor(details.Zone) is > 0m and var fee)
            order.Lines.Add(new OrderLine { LineIndex = order.Lines.Count, ProductName = FeeName, UnitPrice = fee, Quantity = 1 });
        order.Total = order.Lines.Sum(l => l.UnitPrice * l.Quantity);

        if (details.ExpectedPayment != PaymentMethod.Cash || details.PaysWith is not { } bill) return;
        if (bill < order.Total) throw new OrderRejectedException("Lo que paga el cliente no alcanza para el total del pedido.");
        account.PaysWith = bill;
    }

    /// <summary>Corrects what does not change the price. An order the kitchen already has cannot go to another day.</summary>
    public Task CorrectAsync(int accountId, DeliveryCorrection correction, User? actor, int branchId, CancellationToken cancellationToken = default) =>
        _accounts.CorrectAsync(accountId, async (view, orders) =>
        {
            var account = view.Account;
            var clean = Clean(new DeliveryDetails(account.Channel, "-", correction.Phone, correction.Address, correction.AddressNotes));
            (account.Phone, account.Address, account.AddressNotes) = (clean.Phone, clean.Address, clean.AddressNotes);

            foreach (var order in orders) SchedulePromised(order, correction);
            await LinkCustomerAsync(orders[0], account, account.CustomerName, cancellationToken);
        }, actor, branchId, cancellationToken);

    private void SchedulePromised(Order order, DeliveryCorrection correction)
    {
        var promised = correction.PromisedAt is { } time ? BusinessClock.ToUtc(time) : (DateTime?)null;
        if (promised == order.PromisedAtUtc && !order.IsScheduled) return;
        var wasScheduled = order.IsScheduled;
        Schedule(order, correction.PromisedAt, correction.Notice, keepDay: !wasScheduled);
        if (!wasScheduled && order.IsScheduled)
            throw new OrderRejectedException("Cocina ya tiene el pedido. Para otro día, cancelalo y cargalo de nuevo.");
        // Brought forward: the kitchen gets it now, whenever it was taken.
        if (wasScheduled && !order.IsScheduled) order.ReleaseAtUtc = DateTime.UtcNow;
    }

    // The number of an order belongs to the day in which the kitchen gets it.
    private void Schedule(Order order, DateTime? promisedAt, KitchenNotice notice, bool keepDay = false)
    {
        var settings = _storageAccessor.GetCurrent().BusinessSettings.Operational ?? new();
        var now = BusinessClock.Now;
        (order.PromisedAtUtc, order.ReleaseAtUtc) = (null, null);
        if (promisedAt is { } promised)
        {
            if (promised < now.AddMinutes(-1)) throw new OrderRejectedException("La hora prometida ya pasó.");
            if (promised > now.AddDays(MaxDaysAhead)) throw new OrderRejectedException($"Los encargos se toman con hasta {MaxDaysAhead} días de anticipación.");
            order.PromisedAtUtc = BusinessClock.ToUtc(promised);
            var release = settings.BusinessDayOf(promised).AddDays(notice == KitchenNotice.DayBefore ? -1 : 0).AddHours(settings.BusinessDayStartHour);
            if (notice != KitchenNotice.Now && release > now) order.ReleaseAtUtc = BusinessClock.ToUtc(release);
        }
        if (!keepDay)
            order.BusinessDay = DateOnly.FromDateTime(settings.BusinessDayOf(BusinessClock.FromUtc(order.ReleaseAtUtc ?? DateTime.UtcNow)));
    }

    private decimal FeeFor(string? zone)
    {
        var storage = _storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        var zones = storage.BusinessSettings.Operational?.DeliveryZones ?? [];
        if (zones.Count == 0) return 0m;
        return zones.FirstOrDefault(z => string.Equals(z.Name, zone, StringComparison.OrdinalIgnoreCase))?.Fee
            ?? throw new OrderRejectedException(zone == null ? "Elegí la zona de envío." : $"La zona «{zone}» ya no está en la configuración.");
    }

    private static DeliveryDetails Clean(DeliveryDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        if (details.Channel is not (SalesChannel.Pickup or SalesChannel.Delivery))
            throw new OrderRejectedException("Indicá si el pedido se retira o se envía.");
        var delivery = details.Channel == SalesChannel.Delivery;
        var clean = details with
        {
            CustomerName = Text(details.CustomerName, Customer.MaxNameLength, "El nombre")
                ?? throw new OrderRejectedException("Indicá el nombre del cliente."),
            Phone = Text(details.Phone, Customer.MaxPhoneLength, "El teléfono"),
            Address = delivery ? Text(details.Address, Customer.MaxAddressLength, "La dirección") : null,
            AddressNotes = delivery ? Text(details.AddressNotes, Customer.MaxAddressLength, "Las referencias") : null,
            Zone = delivery ? Text(details.Zone, Order.MaxReferenceLength, "La zona") : null
        };
        if (clean.Phone != null && Customer.KeyOf(clean.Phone) == null)
            throw new OrderRejectedException("El teléfono necesita al menos 6 números.");
        if (delivery && clean.Phone == null) throw new OrderRejectedException("Indicá el teléfono: el repartidor puede necesitarlo.");
        if (delivery && clean.Address == null) throw new OrderRejectedException("Indicá la dirección de entrega.");
        return clean;
    }

    private static string? Text(string? value, int max, string label)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        return text.Length <= max ? text : throw new OrderRejectedException($"{label} admite hasta {max} caracteres.");
    }
}
