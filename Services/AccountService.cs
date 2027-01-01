using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>
/// Accounts of the dining room and of what is picked up or delivered: every order ends in one, and the cashier charges it.
/// </summary>
public class AccountService
{
    private readonly ITenantStorageAccessor _storageAccessor;
    private readonly PostgresOrderStore _store;
    private readonly SaleService _sales;

    public AccountService(ITenantStorageAccessor storageAccessor, PostgresOrderStore store, SaleService sales)
    {
        _storageAccessor = storageAccessor;
        _store = store;
        _sales = sales;
    }

    /// <summary>Open accounts, and the closed ones that owe money again because their sale was cancelled.</summary>
    public async Task<SalonView> GetSalonAsync(User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var storage = RequireSalon(actor, out var user);
        await SettleStockAsync(storage, user.BusinessId, branchId, cancellationToken);
        var (accounts, orders, unassigned) = await _store.GetAccountsAsync(user.BusinessId, branchId, takeaway: false, cancellationToken);
        var views = ViewsOf(accounts, orders).Where(v => v.Account.ClosedAtUtc == null || !v.IsSettled).ToList();
        return new SalonView(_storageAccessor.GetCurrent().BusinessSettings.Operational?.DiningSectors ?? [], views, unassigned,
            await GetTipsAsync(user.BusinessId, cancellationToken));
    }

    /// <summary>What is still to be picked up or delivered, and what was handed over but owes money again.</summary>
    public async Task<IReadOnlyList<AccountView>> GetTakeawayAsync(User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var storage = RequireSalon(actor, out var user, Permission.SellPos);
        await SettleStockAsync(storage, user.BusinessId, branchId, cancellationToken);
        var (accounts, orders, _) = await _store.GetAccountsAsync(user.BusinessId, branchId, takeaway: true, cancellationToken);
        var views = ViewsOf(accounts, orders).Where(v => v.Account.ClosedAtUtc == null || !v.IsSettled).ToList();
        // Its order was cancelled, here or from another screen, so nobody is waiting for it.
        foreach (var view in views.Where(v => v.IsVoid && v.Account.ClosedAtUtc == null))
            await _store.CloseAccountAsync(view.Account.Id, cancellationToken);
        return views.Where(v => !v.IsVoid).ToList();
    }

    /// <summary>The courier left with it. Without courier it is back at the counter, for example because nobody was home.</summary>
    public Task DispatchAsync(int accountId, string? courier, User? actor, int branchId, CancellationToken cancellationToken = default) =>
        ChangeTakeawayAsync(accountId, actor, branchId, async view =>
        {
            var name = courier?.Trim();
            if (view.Account.Channel != SalesChannel.Delivery) throw new OrderRejectedException("Ese pedido se retira en el local.");
            RequireReleased(view);
            if (name is { Length: 0 or > Order.MaxReferenceLength })
                throw new OrderRejectedException($"Indicá el repartidor, con hasta {Order.MaxReferenceLength} caracteres.");
            await _store.DispatchAsync(accountId, name, cancellationToken);
        }, cancellationToken);

    /// <summary>The customer received it and it is paid.</summary>
    public Task CompleteAsync(int accountId, User? actor, int branchId, CancellationToken cancellationToken = default) =>
        ChangeTakeawayAsync(accountId, actor, branchId, view =>
        {
            RequireReleased(view);
            return view.IsSettled ? _store.CompleteAsync(accountId, cancellationToken) : throw new OrderRejectedException("Primero cobrá el pedido.");
        }, cancellationToken);

    private static void RequireReleased(AccountView view)
    {
        if (view.IsScheduled) throw new OrderRejectedException("Cocina todavía no recibió ese encargo. Si se entrega antes, corregí el día.");
    }

    /// <summary>Corrects the phone, the address or the time. <paramref name="correct"/> validates and applies the change.</summary>
    internal Task CorrectAsync(int accountId, Func<AccountView, IReadOnlyList<Order>, Task> correct, User? actor, int branchId, CancellationToken cancellationToken) =>
        ChangeTakeawayAsync(accountId, actor, branchId, async view =>
        {
            var orders = view.ActiveOrders.ToList();
            if (orders.Count == 0) throw new OrderRejectedException("El pedido está cancelado.");
            await correct(view, orders);
            await _store.CorrectAsync(view.Account, orders, cancellationToken);
            // Bringing it forward can send it to the kitchen now.
            await SettleStockInGateAsync(view.Account.BusinessId, branchId, cancellationToken);
        }, cancellationToken);

    private async Task ChangeTakeawayAsync(int accountId, User? actor, int branchId, Func<AccountView, Task> change, CancellationToken cancellationToken)
    {
        var storage = RequireSalon(actor, out var user, Permission.SellPos);
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            await change(await RequireOpenTakeawayAsync(accountId, user, branchId, cancellationToken));
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    /// <summary>An order to pick up or deliver that was not handed over yet. The caller holds the gate.</summary>
    internal async Task<AccountView> RequireOpenTakeawayAsync(int accountId, User user, int branchId, CancellationToken cancellationToken)
    {
        var view = await RequireAccountAsync(accountId, user, branchId, cancellationToken);
        if (!view.Account.IsTakeaway) throw new OrderRejectedException("Esa cuenta es del salón.");
        if (view.Account.ClosedAtUtc != null) throw new OrderRejectedException("El pedido ya se entregó.");
        return view;
    }

    private async Task<IReadOnlyList<WaiterTips>> GetTipsAsync(int businessId, CancellationToken cancellationToken)
    {
        var tips = _sales.GetTipsToday();
        if (tips.Count == 0) return [];
        var waiters = await _store.GetWaitersAsync(businessId, tips.Keys.ToList(), cancellationToken);
        return tips.GroupBy(t => waiters.GetValueOrDefault(t.Key, "Sin mozo"), t => t.Value)
            .Select(g => new WaiterTips(g.Key, g.Sum())).OrderBy(t => t.Waiter, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>The sale that charges what is still unpaid. It is not registered until <see cref="ChargeAsync"/>.</summary>
    /// <param name="units">Units of each line to charge now, to split the account by product. Null charges everything.</param>
    public static Sale PrepareCharge(AccountView view, IReadOnlyDictionary<int, int>? units = null)
    {
        var charge = new Sale
        {
            AccountId = view.Account.Id,
            ClientOperationId = Guid.NewGuid(),
            Items = view.Lines.Select(l => (Line: l, Quantity: Math.Min(view.Unpaid(l), units?.GetValueOrDefault(l.Id) ?? int.MaxValue)))
                .Where(c => c.Quantity > 0).Select(c => new SaleItem
            {
                OrderLineId = c.Line.Id,
                ProductId = c.Line.ProductId,
                ProductName = c.Line.ProductName,
                Price = c.Line.UnitPrice,
                Quantity = c.Quantity,
                Notes = c.Line.Notes,
                SelectedOptionsSummary = c.Line.OptionsSummary
            }).ToList()
        };
        (charge.DiscountType, charge.DiscountValue) = view.DiscountFor(charge.Subtotal);
        return charge;
    }

    /// <summary>What is still unpaid as it would be charged with another discount, to validate it before storing it.</summary>
    public static Sale PreviewDiscount(AccountView view, DiscountType type, decimal value)
    {
        var charge = PrepareCharge(view);
        (charge.DiscountType, charge.DiscountValue) = (type, value);
        return charge;
    }

    /// <summary>
    /// Stores the discount of everything the account still owes, so it survives charging it in parts. What was already
    /// charged does not change.
    /// </summary>
    public async Task SetDiscountAsync(int accountId, DiscountType type, decimal value, User? actor, User? supervisor, int branchId,
        CancellationToken cancellationToken = default)
    {
        var storage = RequireSalon(actor, out var user, Permission.SellPos);
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            var view = await RequireAccountAsync(accountId, user, branchId, cancellationToken);
            if (!view.HasUnpaidLines) throw new OrderRejectedException("La cuenta ya no tiene nada por cobrar.");
            value = Math.Round(value, 4);
            var charge = PreviewDiscount(view, type, value);
            var (isValid, errorMessage) = SaleService.ValidateDiscount(type, value, charge.Subtotal, "El descuento de la cuenta");
            if (!isValid) throw new OrderRejectedException(errorMessage);
            // Somebody who needs no PIN authorizes it too: another cashier can charge the rest.
            var authorizer = RolePermissions.HasPermission(user.Role, Permission.AuthorizeSupervisorAction)
                ? user : _sales.RequireDiscountAuthorization(charge, user, user, supervisor);
            await _store.SetDiscountAsync(accountId, type, type == DiscountType.Fixed ? value + view.FixedDiscountTaken : value,
                type == DiscountType.None ? null : authorizer?.Id, cancellationToken);
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    /// <summary>Who allowed the stored discount, as long as that user can still allow it.</summary>
    public User? DiscountSupervisorOf(TableAccount account)
    {
        if (account.DiscountAuthorizedByUserId is not int id) return null;
        var storage = _storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        return storage.Users.FirstOrDefault(u => u.Id == id && u.IsActive && RolePermissions.HasPermission(u.Role, Permission.AuthorizeSupervisorAction));
    }

    /// <summary>
    /// Registers a sale made by <see cref="PrepareCharge"/>, paid with the given payments and what was already paid on
    /// account. Repeating it with the same sale charges only once.
    /// </summary>
    public async Task<Sale> ChargeAsync(Sale charge, List<SalePayment> payments, User? actor, User? supervisor, int branchId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(charge);
        var storage = RequireSalon(actor, out var user, Permission.SellPos);
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            var view = await RequireAccountAsync(charge.AccountId ?? 0, user, branchId, cancellationToken);
            var lines = view.Lines.ToDictionary(l => l.Id);
            // The stored sale does not share lines with the one on the screen, which stays usable if saving fails.
            var sale = new Sale
            {
                AccountId = view.Account.Id,
                Channel = view.Account.Channel,
                ClientOperationId = charge.ClientOperationId,
                DiscountType = charge.DiscountType,
                DiscountValue = charge.DiscountValue,
                Payments = payments,
                Items = charge.Items.Select(item => lines.TryGetValue(item.OrderLineId ?? 0, out var line)
                    ? new SaleItem
                    {
                        OrderLineId = line.Id,
                        ProductId = line.ProductId,
                        ProductName = line.ProductName,
                        Price = line.UnitPrice,
                        Quantity = item.Quantity,
                        Notes = line.Notes,
                        SelectedOptionsSummary = line.OptionsSummary
                    }
                    : throw new InvalidOperationException("La cuenta cambió: un producto ya no está. Revisala antes de cobrar.")).ToList()
            };
            // A charge that was already registered keeps the discount it had, so that repeating it finds it.
            if (!_sales.IsRegistered(sale.ClientOperationId) && view.DiscountFor(sale.Subtotal) != (sale.DiscountType, sale.DiscountValue))
                throw new InvalidOperationException("La cuenta o su descuento cambiaron. Revisala antes de cobrar.");
            _sales.AddForAccount(sale, user, supervisor ?? DiscountSupervisorOf(view.Account), lines.ToDictionary(l => l.Key, l => l.Value.ActiveQuantity));
            return sale;
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    /// <summary>
    /// Receives part of what the account owes without choosing products, as when people split it in equal parts. What
    /// covers all of it is not a payment on account: it is charged with <see cref="ChargeAsync"/>.
    /// </summary>
    public async Task PayOnAccountAsync(int accountId, Guid operationId, List<SalePayment> payments, User? actor, int branchId,
        CancellationToken cancellationToken = default)
    {
        var storage = RequireSalon(actor, out var user, Permission.SellPos);
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            var view = await RequireAccountAsync(accountId, user, branchId, cancellationToken);
            _sales.AddAccountPayment(accountId, view.Account.Name, view.Due, operationId, payments, user);
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    /// <summary>Gives back a payment on account that no sale took yet.</summary>
    public async Task VoidPaymentAsync(int paymentId, User? actor, User? supervisor, CancellationToken cancellationToken = default)
    {
        var storage = RequireSalon(actor, out _, Permission.SellPos);
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            _sales.VoidAccountPayment(paymentId, supervisor ?? actor);
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    /// <summary>The people changed to another table: the account goes with them, and its orders show the new name.</summary>
    public async Task MoveAsync(int accountId, string? name, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var storage = RequireSalon(actor, out var user);
        var target = name?.Trim() ?? string.Empty;
        if (target.Length is 0 or > Order.MaxReferenceLength)
            throw new OrderRejectedException($"Indicá la mesa nueva, con hasta {Order.MaxReferenceLength} caracteres.");
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            var account = (await RequireAccountAsync(accountId, user, branchId, cancellationToken)).Account;
            if (account.ClosedAtUtc != null) throw new OrderRejectedException("La mesa ya se cerró.");
            if (account.IsTakeaway) throw new OrderRejectedException("Ese pedido no está en una mesa.");
            if (!await _store.MoveAccountAsync(account, target, cancellationToken))
                throw new OrderRejectedException($"«{target}» ya tiene una cuenta abierta. Elegí una mesa libre.");
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    /// <summary>Frees the table. It is explicit because people may stay, or order again, after paying.</summary>
    public async Task CloseAsync(int accountId, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var storage = RequireSalon(actor, out var user);
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            var view = await RequireAccountAsync(accountId, user, branchId, cancellationToken);
            if (view.Account.IsTakeaway) throw new OrderRejectedException("Ese pedido se entrega desde «Retiro y envíos».");
            if (!view.IsSettled)
                throw new OrderRejectedException($"La cuenta «{view.Account.Name}» todavía no se cobró por completo.");
            await _store.CloseAccountAsync(accountId, cancellationToken);
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    /// <summary>Puts an order that arrived after its account was closed in the open account with its name, or in a new one.</summary>
    public async Task AssignAsync(int orderId, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var storage = RequireSalon(actor, out var user, Permission.SellPos);
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            var order = await _store.GetAsync(user.BusinessId, orderId, cancellationToken);
            if (order is not { AccountId: null, SaleId: null, CancelledAtUtc: null } || order.BranchId != branchId)
                throw new OrderRejectedException("El pedido cambió: ya está en una cuenta o se canceló.");
            var account = await _store.OpenAccountAsync(user.BusinessId, branchId, order.Reference, null,
                order.TakenByUserId, order.TakenByUsername, cancellationToken);
            await _store.AssignAsync(orderId, account.Id, cancellationToken);
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    /// <summary>
    /// The account of a new order, or null when the waiter took it for one that was already closed: it could be charged
    /// to other people. The caller holds the gate.
    /// </summary>
    internal async Task<TableAccount?> FindForOrderAsync(OrderRequest request, Order order, CancellationToken cancellationToken)
    {
        if (request.AccountId is int known)
        {
            var account = await _store.GetAccountAsync(order.BusinessId, known, cancellationToken);
            return account is { ClosedAtUtc: null, IsTakeaway: false } && account.BranchId == order.BranchId ? account : null;
        }
        return await _store.OpenAccountAsync(order.BusinessId, order.BranchId, order.Reference,
            request.Guests is > 0 and <= TableAccount.MaxGuests ? request.Guests : null, order.TakenByUserId, order.TakenByUsername, cancellationToken);
    }

    /// <summary>
    /// Applies the orders whose stock is pending. Called after storing or cancelling one and whenever they are read, so
    /// a failure between both steps is completed by the next screen that asks.
    /// </summary>
    internal async Task SettleStockAsync(DataStorageService storage, int businessId, int branchId, CancellationToken cancellationToken)
    {
        if (!await _store.HasPendingStockAsync(businessId, branchId, cancellationToken)) return;
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            await SettleStockInGateAsync(businessId, branchId, cancellationToken);
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    internal async Task SettleStockInGateAsync(int businessId, int branchId, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var order in await _store.GetPendingStockAsync(businessId, branchId, cancellationToken))
            {
                _sales.SettleOrderStock(order);
                await _store.MarkStockSettledAsync(order.Id, cancellationToken);
            }
        }
        catch (Exception ex) when (DatabaseFailure.IsCauseOf(ex) || ex is TimeoutException)
        {
            // The order is stored and stays pending; it must not look rejected because of its stock.
        }
    }

    /// <summary>Units of each line of the order that were already charged.</summary>
    internal IReadOnlyDictionary<int, int> PaidUnitsOf(Order order)
    {
        if (order.AccountId is not int accountId) return new Dictionary<int, int>();
        var paid = _sales.GetPaidUnits(new HashSet<int> { accountId });
        return order.Lines.ToDictionary(l => l.Id, l => paid.GetValueOrDefault(l.Id));
    }

    private async Task<AccountView> RequireAccountAsync(int accountId, User user, int branchId, CancellationToken cancellationToken)
    {
        var account = await _store.GetAccountAsync(user.BusinessId, accountId, cancellationToken);
        if (account == null || account.BranchId != branchId)
            throw new OrderRejectedException("No encontramos esa cuenta.");
        return ViewsOf([account], await _store.GetByAccountAsync(accountId, cancellationToken)).Single();
    }

    private IEnumerable<AccountView> ViewsOf(IReadOnlyList<TableAccount> accounts, IReadOnlyList<Order> orders)
    {
        var ids = accounts.Select(a => a.Id).ToHashSet();
        var (paid, payments, fixedDiscounts) = _sales.GetAccountPayments(ids);
        var byAccount = orders.ToLookup(o => o.AccountId);
        return accounts.Select(a => new AccountView(a, byAccount[a.Id].ToList(), paid, payments[a.Id].ToList(), fixedDiscounts.GetValueOrDefault(a.Id)));
    }

    private DataStorageService RequireSalon(User? actor, out User user, Permission? permission = null)
    {
        _storageAccessor.RequireModuleAccess(AppModule.SalonAndProduction);
        var storage = _storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        user = storage.RequireLivePermission(actor, permission
            ?? (actor != null && RolePermissions.HasPermission(actor.Role, Permission.SellPos) ? Permission.SellPos : Permission.TakeTableOrders));
        return storage;
    }
}
