using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Accounts of the dining room: every order of a table ends in one, and the cashier charges it.</summary>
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
        var (accounts, orders, unassigned) = await _store.GetAccountsAsync(user.BusinessId, branchId, cancellationToken);
        var views = ViewsOf(accounts, orders).Where(v => v.Account.ClosedAtUtc == null || v.Due > 0m).ToList();
        return new SalonView(_storageAccessor.GetCurrent().BusinessSettings.Operational?.DiningSectors ?? [], views, unassigned);
    }

    /// <summary>The sale that charges what is still unpaid. It is not registered until <see cref="ChargeAsync"/>.</summary>
    public static Sale PrepareCharge(AccountView view) => new()
    {
        AccountId = view.Account.Id,
        ClientOperationId = Guid.NewGuid(),
        Items = view.Lines.Where(l => view.Unpaid(l) > 0).Select(l => new SaleItem
        {
            OrderLineId = l.Id,
            ProductId = l.ProductId,
            ProductName = l.ProductName,
            Price = l.UnitPrice,
            Quantity = view.Unpaid(l),
            Notes = l.Notes,
            SelectedOptionsSummary = l.OptionsSummary
        }).ToList()
    };

    /// <summary>Registers a sale made by <see cref="PrepareCharge"/>. Repeating it with the same sale charges only once.</summary>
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
            _sales.AddForAccount(sale, user, supervisor, lines.ToDictionary(l => l.Key, l => l.Value.Quantity));
            return sale;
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
            if (view.Due > 0m)
                throw new OrderRejectedException($"La cuenta «{view.Account.Name}» todavía tiene productos sin cobrar.");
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
            return account is { ClosedAtUtc: null } && account.BranchId == order.BranchId ? account : null;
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

    internal bool HasPaidLines(Order order)
    {
        if (order.AccountId is not int accountId) return false;
        var paid = _sales.GetPaidUnits(new HashSet<int> { accountId });
        return order.Lines.Any(l => paid.GetValueOrDefault(l.Id) > 0);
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
        var paid = _sales.GetPaidUnits(accounts.Select(a => a.Id).ToHashSet());
        var byAccount = orders.ToLookup(o => o.AccountId);
        return accounts.Select(a => new AccountView(a, byAccount[a.Id].ToList(), paid));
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
