using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Stores each order once, however many times the device sends it.</summary>
public class PostgresOrderStore
{
    private const int NumberAttempts = 25;
    // Orders nobody closed leave the screens before the next shift. Not by business day: at midnight the kitchen is still working.
    private static readonly TimeSpan ShiftWindow = TimeSpan.FromHours(12);

    private readonly IDbContextFactory<GastroDbContext> _dbFactory;

    public PostgresOrderStore(IDbContextFactory<GastroDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<Order?> FindAsync(int businessId, Guid clientOrderId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Orders.AsNoTracking().Include(o => o.Lines.OrderBy(l => l.LineIndex))
            .FirstOrDefaultAsync(o => o.BusinessId == businessId && o.ClientOrderId == clientOrderId, cancellationToken);
    }

    public async Task<bool> BranchExistsAsync(int businessId, int branchId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Branches.AnyAsync(b => b.BusinessId == businessId && b.Id == branchId, cancellationToken);
    }

    /// <summary>Returns the stored order: the given one, or the one a simultaneous request stored first.</summary>
    /// <param name="account">
    /// Account that pays it: a new one, or an open one whose bill changes with the order. Both are stored together or not at all.
    /// </param>
    public async Task<Order> AddAsync(Order order, CancellationToken cancellationToken = default, TableAccount? account = null)
    {
        var isNewAccount = account is { Id: 0 };
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            order.Number = 1 + (await db.Orders.Where(o => o.BranchId == order.BranchId && o.BusinessDay == order.BusinessDay)
                .MaxAsync(o => (int?)o.Number, cancellationToken) ?? 0);
            try
            {
                if (isNewAccount)
                {
                    db.TableAccounts.Add(account!);
                    await db.SaveChangesAsync(cancellationToken);
                    order.AccountId = account!.Id;
                }
                else if (account != null)
                {
                    await db.TableAccounts.Where(a => a.Id == account.Id)
                        .ExecuteUpdateAsync(row => row.SetProperty(a => a.PaysWith, account.PaysWith), cancellationToken);
                }
                db.Orders.Add(order);
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return order;
            }
            catch (DbUpdateException)
            {
                await transaction.RollbackAsync(cancellationToken);
                if (await FindAsync(order.BusinessId, order.ClientOrderId, cancellationToken) is { } stored) return stored;
                // Another order took the same number: a unique index keeps them apart, so it only has to try the next one.
                if (attempt == NumberAttempts) throw;
                order.Id = 0;
                if (isNewAccount) account!.Id = 0;
                order.Lines.ForEach(l => (l.Id, l.OrderId) = (0, 0));
            }
        }
    }

    // Taken in the shift, or promised for it or for later, once it is time to prepare them.
    private static IQueryable<Order> Current(GastroDbContext db, int businessId, int branchId)
    {
        var now = DateTime.UtcNow;
        var since = now - ShiftWindow;
        return db.Orders.Where(o => o.BusinessId == businessId && o.BranchId == branchId && (o.ReceivedAtUtc > since || o.PromisedAtUtc > since)
            && (o.ReleaseAtUtc == null || o.ReleaseAtUtc <= now));
    }

    // The stock of an order for another day leaves when the kitchen gets it.
    private static IQueryable<Order> PendingStock(GastroDbContext db, int businessId, int branchId)
    {
        var now = DateTime.UtcNow;
        return db.Orders.Where(o => o.BusinessId == businessId && o.BranchId == branchId && o.StockSettledAtUtc == null
            && (o.ReleaseAtUtc == null || o.ReleaseAtUtc <= now || o.CancelledAtUtc != null));
    }

    /// <summary>What is still to be prepared, what is ready but not served, and the cancellations the kitchen did not see yet.</summary>
    public async Task<IReadOnlyList<Order>> GetForKitchenAsync(int businessId, int branchId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var orders = await Current(db, businessId, branchId).AsNoTracking().Include(o => o.Lines.OrderBy(l => l.LineIndex))
            .Where(o => !o.KitchenAlreadyTold
                // It already left with the courier.
                && !db.TableAccounts.Any(a => a.Id == o.AccountId && a.DispatchedAtUtc != null)
                && (o.CancelledAtUtc == null
                    ? o.DeliveredAtUtc == null && o.Lines.Any(l => l.PreparationArea != null)
                    // Cancelled before the kitchen got it: there is nothing to tell.
                    : (o.ReleaseAtUtc == null || o.CancelledAtUtc > o.ReleaseAtUtc)
                        && o.Lines.Any(l => l.PreparationArea != null && l.Status != PreparationStatus.CancellationSeen)))
            .OrderBy(o => o.TakenAtUtc).ThenBy(o => o.Id)
            .ToListAsync(cancellationToken);
        await MarkAdditionsAsync(db, orders, cancellationToken);
        return orders;
    }

    // What was added to an order to pick up or deliver shows the number of that order, so they leave together.
    private static async Task MarkAdditionsAsync(GastroDbContext db, IReadOnlyList<Order> orders, CancellationToken cancellationToken)
    {
        var accountIds = orders.Where(o => o.Channel is SalesChannel.Pickup or SalesChannel.Delivery).Select(o => o.AccountId).Distinct().ToList();
        if (accountIds.Count == 0) return;
        var active = (await db.Orders.Where(o => accountIds.Contains(o.AccountId) && o.CancelledAtUtc == null)
            .Select(o => new { o.Id, o.Number, o.AccountId }).ToListAsync(cancellationToken)).ToLookup(o => o.AccountId);
        foreach (var order in orders.Where(o => o.AccountId != null))
            if (active[order.AccountId].MinBy(o => o.Id) is { } main && main.Id < order.Id) order.AddedToNumber = main.Number;
    }

    /// <summary>False when the order no longer accepts that change.</summary>
    public async Task<bool> SetPreparationAsync(int businessId, int branchId, int orderId, string area, PreparationStatus status,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var forCancelled = status == PreparationStatus.CancellationSeen;
        DateTime? readyAt = status == PreparationStatus.Ready ? DateTime.UtcNow : null;
        if (forCancelled && await db.Set<OrderLine>()
                .Where(l => l.OrderId == orderId && l.PreparationArea == area && db.Orders.Any(o => o.Id == orderId
                    && o.BusinessId == businessId && o.BranchId == branchId && o.CancelledAtUtc == null))
                .ExecuteUpdateAsync(row => row.SetProperty(l => l.RemovedSeenQuantity, l => l.RemovedQuantity), cancellationToken) > 0)
            return true;
        return await db.Set<OrderLine>()
            .Where(l => l.OrderId == orderId && l.PreparationArea == area && db.Orders.Any(o => o.Id == orderId
                && o.BusinessId == businessId && o.BranchId == branchId && o.DeliveredAtUtc == null && (o.CancelledAtUtc != null) == forCancelled))
            .ExecuteUpdateAsync(row => row.SetProperty(l => l.Status, status).SetProperty(l => l.ReadyAtUtc, readyAt), cancellationToken) > 0;
    }

    public async Task<bool> DeliverAsync(int businessId, int orderId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Orders.Where(o => o.Id == orderId && o.BusinessId == businessId && o.CancelledAtUtc == null)
            .ExecuteUpdateAsync(row => row.SetProperty(o => o.DeliveredAtUtc, o => o.DeliveredAtUtc ?? DateTime.UtcNow), cancellationToken) > 0;
    }

    /// <summary>
    /// Cancels all of them or none. False when one was already served, or when the kitchen started and only untouched
    /// orders can be cancelled.
    /// </summary>
    public async Task<bool> CancelAsync(int businessId, IReadOnlyCollection<int> orderIds, int userId, bool evenIfStarted, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var cancelled = await db.Orders.Where(o => orderIds.Contains(o.Id) && o.BusinessId == businessId && o.DeliveredAtUtc == null
                && (evenIfStarted || o.CancelledAtUtc != null
                    || (!o.KitchenAlreadyTold && o.Lines.All(l => l.Status == PreparationStatus.Received))))
            .ExecuteUpdateAsync(row => row
                // Its ingredients have to go back; when it came from a sale, cancelling the sale returns them.
                .SetProperty(o => o.StockSettledAtUtc, o => o.CancelledAtUtc == null && o.SaleId == null ? null : o.StockSettledAtUtc)
                .SetProperty(o => o.CancelledAtUtc, o => o.CancelledAtUtc ?? DateTime.UtcNow)
                .SetProperty(o => o.CancelledByUserId, o => o.CancelledByUserId ?? userId), cancellationToken);
        if (cancelled != orderIds.Count) return false;
        await transaction.CommitAsync(cancellationToken);
        return cancelled > 0;
    }

    /// <summary>
    /// Takes units out of a line that was already sent. False when they are no longer there, or when the kitchen started
    /// and only untouched lines can change. An order left without products is cancelled, unless it was already served.
    /// </summary>
    public async Task<bool> RemoveUnitsAsync(int businessId, int orderId, int lineId, int quantity, string reason, int userId, bool evenIfStarted,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var changed = await db.Set<OrderLine>()
            .Where(l => l.Id == lineId && l.OrderId == orderId && l.Quantity - l.RemovedQuantity >= quantity
                && (evenIfStarted || l.Status == PreparationStatus.Received)
                && db.Orders.Any(o => o.Id == orderId && o.BusinessId == businessId && o.CancelledAtUtc == null && o.SaleId == null
                    && (evenIfStarted || (!o.KitchenAlreadyTold && o.DeliveredAtUtc == null))))
            .ExecuteUpdateAsync(row => row.SetProperty(l => l.RemovedQuantity, l => l.RemovedQuantity + quantity)
                .SetProperty(l => l.RemovalReason, reason).SetProperty(l => l.RemovedByUserId, userId), cancellationToken);
        if (changed == 0) return false;

        var order = await db.Orders.Include(o => o.Lines).FirstAsync(o => o.Id == orderId, cancellationToken);
        order.Total = order.Lines.Sum(l => l.UnitPrice * l.ActiveQuantity);
        order.StockSettledAtUtc = null;
        if (order.DeliveredAtUtc == null && order.Lines.All(l => l.ActiveQuantity == 0))
            (order.CancelledAtUtc, order.CancelledByUserId) = (DateTime.UtcNow, userId);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<Order?> GetAsync(int businessId, int orderId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Orders.AsNoTracking().Include(o => o.Lines.OrderBy(l => l.LineIndex))
            .FirstOrDefaultAsync(o => o.BusinessId == businessId && o.Id == orderId, cancellationToken);
    }

    /// <summary>Orders of the shift that were not served yet, oldest first.</summary>
    public async Task<IReadOnlyList<Order>> GetActiveAsync(int businessId, int branchId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var orders = await Current(db, businessId, branchId).AsNoTracking().Include(o => o.Lines.OrderBy(l => l.LineIndex))
            .Where(o => o.DeliveredAtUtc == null && o.CancelledAtUtc == null)
            .OrderBy(o => o.TakenAtUtc).ThenBy(o => o.Id)
            .ToListAsync(cancellationToken);
        await MarkAdditionsAsync(db, orders, cancellationToken);
        return orders;
    }

    // ---- Accounts ----

    public async Task<TableAccount?> GetAccountAsync(int businessId, int accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.TableAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId && a.BusinessId == businessId, cancellationToken);
    }

    /// <summary>The open account with that name, or a new one.</summary>
    public async Task<TableAccount> OpenAccountAsync(int businessId, int branchId, string name, int? guests, int waiterId, string waiterName,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var key = TableAccount.KeyOf(name);
        var account = await db.TableAccounts.FirstOrDefaultAsync(
            a => a.BusinessId == businessId && a.BranchId == branchId && a.NameKey == key && a.ClosedAtUtc == null, cancellationToken);
        if (account != null) return account;

        account = new TableAccount
        {
            BusinessId = businessId, BranchId = branchId, Name = name.Trim(), NameKey = key, Guests = guests,
            WaiterUserId = waiterId, WaiterUsername = waiterName, OpenedAtUtc = DateTime.UtcNow
        };
        db.TableAccounts.Add(account);
        await db.SaveChangesAsync(cancellationToken);
        return account;
    }

    public async Task SetDiscountAsync(int accountId, DiscountType type, decimal value, int? authorizedByUserId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await db.TableAccounts.Where(a => a.Id == accountId)
            .ExecuteUpdateAsync(row => row.SetProperty(a => a.DiscountType, type).SetProperty(a => a.DiscountValue, value)
                .SetProperty(a => a.DiscountAuthorizedByUserId, authorizedByUserId), cancellationToken);
    }

    public async Task CloseAccountAsync(int accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await db.TableAccounts.Where(a => a.Id == accountId && a.ClosedAtUtc == null)
            .ExecuteUpdateAsync(row => row.SetProperty(a => a.ClosedAtUtc, DateTime.UtcNow), cancellationToken);
    }

    /// <summary>False when that name already has an open account. The caller holds the gate.</summary>
    public async Task<bool> MoveAccountAsync(TableAccount account, string name, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var key = TableAccount.KeyOf(name);
        if (await db.TableAccounts.AnyAsync(a => a.Id != account.Id && a.BranchId == account.BranchId && a.NameKey == key && a.ClosedAtUtc == null, cancellationToken))
            return false;
        await db.TableAccounts.Where(a => a.Id == account.Id)
            .ExecuteUpdateAsync(row => row.SetProperty(a => a.Name, name).SetProperty(a => a.NameKey, key), cancellationToken);
        await db.Orders.Where(o => o.AccountId == account.Id).ExecuteUpdateAsync(row => row.SetProperty(o => o.Reference, name), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>The order left with a courier, or came back to the counter when there is none.</summary>
    public async Task DispatchAsync(int accountId, string? courier, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        DateTime? now = courier == null ? null : DateTime.UtcNow;
        await db.TableAccounts.Where(a => a.Id == accountId && a.ClosedAtUtc == null)
            .ExecuteUpdateAsync(row => row.SetProperty(a => a.Courier, courier).SetProperty(a => a.DispatchedAtUtc, now), cancellationToken);
    }

    /// <summary>
    /// Stores the corrected phone, address and time. When its orders change the day in which the kitchen gets them, they
    /// take the next numbers of that day. The caller holds the gate.
    /// </summary>
    public async Task CorrectAsync(TableAccount account, IReadOnlyList<Order> orders, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var previousCustomer = await db.TableAccounts.Where(a => a.Id == account.Id).Select(a => a.CustomerId).FirstAsync(cancellationToken);
            await db.TableAccounts.Where(a => a.Id == account.Id).ExecuteUpdateAsync(row => row.SetProperty(a => a.Phone, account.Phone)
                .SetProperty(a => a.CustomerId, account.CustomerId).SetProperty(a => a.Address, account.Address).SetProperty(a => a.AddressNotes, account.AddressNotes), cancellationToken);
            // A customer that only existed because of the mistaken phone.
            if (previousCustomer != account.CustomerId)
                await db.Customers.Where(c => c.Id == previousCustomer && !db.TableAccounts.Any(a => a.CustomerId == c.Id)).ExecuteDeleteAsync(cancellationToken);
            try
            {
                foreach (var order in orders)
                {
                    var stored = await db.Orders.FirstAsync(o => o.Id == order.Id, cancellationToken);
                    if (stored.BusinessDay != order.BusinessDay)
                        stored.Number = 1 + (await db.Orders.Where(o => o.BranchId == order.BranchId && o.BusinessDay == order.BusinessDay)
                            .MaxAsync(o => (int?)o.Number, cancellationToken) ?? 0);
                    (stored.BusinessDay, stored.PromisedAtUtc, stored.ReleaseAtUtc) = (order.BusinessDay, order.PromisedAtUtc, order.ReleaseAtUtc);
                    // One at a time: the next one takes the number after this.
                    await db.SaveChangesAsync(cancellationToken);
                }
                await transaction.CommitAsync(cancellationToken);
                return;
            }
            catch (DbUpdateException) when (attempt < NumberAttempts)
            {
                // Another order took the same number.
            }
        }
    }

    /// <summary>The customer has it: its orders are delivered and the account closed.</summary>
    public async Task CompleteAsync(int accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Orders.Where(o => o.AccountId == accountId && o.CancelledAtUtc == null && o.DeliveredAtUtc == null)
            .ExecuteUpdateAsync(row => row.SetProperty(o => o.DeliveredAtUtc, DateTime.UtcNow), cancellationToken);
        await db.TableAccounts.Where(a => a.Id == accountId && a.ClosedAtUtc == null)
            .ExecuteUpdateAsync(row => row.SetProperty(a => a.ClosedAtUtc, DateTime.UtcNow), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Who gets the tips of each account: the courier who took it, or its waiter.</summary>
    public async Task<IReadOnlyDictionary<int, string>> GetWaitersAsync(int businessId, IReadOnlyCollection<int> accountIds,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.TableAccounts.Where(a => a.BusinessId == businessId && accountIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => a.Courier ?? a.WaiterUsername, cancellationToken);
    }

    public async Task AssignAsync(int orderId, int accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(row => row.SetProperty(o => o.AccountId, accountId), cancellationToken);
    }

    public async Task<IReadOnlyList<Order>> GetByAccountAsync(int accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Orders.AsNoTracking().Include(o => o.Lines.OrderBy(l => l.LineIndex))
            .Where(o => o.AccountId == accountId).OrderBy(o => o.Id).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Every open account, however old, the ones closed in the shift, and the recent orders without account: of the
    /// dining room, or the ones to pick up and deliver.
    /// </summary>
    public async Task<(IReadOnlyList<TableAccount> Accounts, IReadOnlyList<Order> Orders, IReadOnlyList<Order> Unassigned)> GetAccountsAsync(
        int businessId, int branchId, bool takeaway, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var since = DateTime.UtcNow - ShiftWindow;
        // They are still owed, so they stay longer than the shift.
        var unassignedSince = DateTime.UtcNow.AddDays(-7);
        var query = db.TableAccounts.AsNoTracking().Where(a => a.BusinessId == businessId && a.BranchId == branchId
            && (a.Channel != SalesChannel.Salon) == takeaway && (a.ClosedAtUtc == null || a.ClosedAtUtc > since));
        var accounts = await query.OrderBy(a => a.OpenedAtUtc).ToListAsync(cancellationToken);
        var orders = await db.Orders.AsNoTracking().Include(o => o.Lines.OrderBy(l => l.LineIndex))
            .Where(o => query.Any(a => a.Id == o.AccountId) || (!takeaway && o.BusinessId == businessId && o.BranchId == branchId && o.ReceivedAtUtc > unassignedSince
                && o.AccountId == null && o.SaleId == null && o.CancelledAtUtc == null))
            .OrderBy(o => o.Id).ToListAsync(cancellationToken);
        return (accounts, orders.Where(o => o.AccountId != null).ToList(), orders.Where(o => o.AccountId == null).ToList());
    }

    // ---- Stock still to be applied ----

    public async Task<bool> HasPendingStockAsync(int businessId, int branchId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await PendingStock(db, businessId, branchId).AnyAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Order>> GetPendingStockAsync(int businessId, int branchId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await PendingStock(db, businessId, branchId).AsNoTracking().Include(o => o.Lines.OrderBy(l => l.LineIndex))
            .OrderBy(o => o.Id).ToListAsync(cancellationToken);
    }

    /// <summary>The orders for another day that the kitchen does not have yet.</summary>
    public async Task<IReadOnlyList<Order>> GetScheduledAsync(int businessId, int branchId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Orders.AsNoTracking().Include(o => o.Lines)
            .Where(o => o.BusinessId == businessId && o.BranchId == branchId && o.PromisedAtUtc != null && o.CancelledAtUtc == null
                && o.ReleaseAtUtc > DateTime.UtcNow)
            .ToListAsync(cancellationToken);
    }

    public async Task MarkStockSettledAsync(int orderId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Orders.Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(row => row.SetProperty(o => o.StockSettledAtUtc, DateTime.UtcNow), cancellationToken);
    }

    /// <summary>Latest orders of the shift that the user took or delivered.</summary>
    public async Task<IReadOnlyList<Order>> GetRecentAsync(int businessId, int branchId, int userId, int count,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var since = DateTime.UtcNow - ShiftWindow;
        return await db.Orders.AsNoTracking().Include(o => o.Lines.OrderBy(l => l.LineIndex))
            .Where(o => o.BusinessId == businessId && o.BranchId == branchId && o.ReceivedAtUtc > since && (o.TakenByUserId == userId || o.SentByUserId == userId))
            .OrderByDescending(o => o.Id)
            .Take(count)
            .ToListAsync(cancellationToken);
    }
}
