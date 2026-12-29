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
    public async Task<Order> AddAsync(Order order, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            order.Number = 1 + (await db.Orders.Where(o => o.BranchId == order.BranchId && o.BusinessDay == order.BusinessDay)
                .MaxAsync(o => (int?)o.Number, cancellationToken) ?? 0);
            db.Orders.Add(order);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return order;
            }
            catch (DbUpdateException)
            {
                if (await FindAsync(order.BusinessId, order.ClientOrderId, cancellationToken) is { } stored) return stored;
                // Another order took the same number: a unique index keeps them apart, so it only has to try the next one.
                if (attempt == NumberAttempts) throw;
                order.Id = 0;
                order.Lines.ForEach(l => (l.Id, l.OrderId) = (0, 0));
            }
        }
    }

    /// <summary>What is still to be prepared, what is ready but not served, and the cancellations the kitchen did not see yet.</summary>
    public async Task<IReadOnlyList<Order>> GetForKitchenAsync(int businessId, int branchId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var since = DateTime.UtcNow - ShiftWindow;
        return await db.Orders.AsNoTracking().Include(o => o.Lines.OrderBy(l => l.LineIndex))
            .Where(o => o.BusinessId == businessId && o.BranchId == branchId && o.ReceivedAtUtc > since && !o.KitchenAlreadyTold
                && (o.CancelledAtUtc == null
                    ? o.DeliveredAtUtc == null && o.Lines.Any(l => l.PreparationArea != null)
                    : o.Lines.Any(l => l.PreparationArea != null && l.Status != PreparationStatus.CancellationSeen)))
            .OrderBy(o => o.TakenAtUtc).ThenBy(o => o.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>False when the order no longer accepts that change.</summary>
    public async Task<bool> SetPreparationAsync(int businessId, int branchId, int orderId, string area, PreparationStatus status,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var forCancelled = status == PreparationStatus.CancellationSeen;
        DateTime? readyAt = status == PreparationStatus.Ready ? DateTime.UtcNow : null;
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

    /// <summary>False when it was already served, or when the kitchen started and only untouched orders can be cancelled.</summary>
    public async Task<bool> CancelAsync(int businessId, int orderId, int userId, bool evenIfStarted, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Orders.Where(o => o.Id == orderId && o.BusinessId == businessId && o.DeliveredAtUtc == null
                && (evenIfStarted || o.CancelledAtUtc != null
                    || (!o.KitchenAlreadyTold && o.Lines.All(l => l.Status == PreparationStatus.Received))))
            .ExecuteUpdateAsync(row => row
                .SetProperty(o => o.CancelledAtUtc, o => o.CancelledAtUtc ?? DateTime.UtcNow)
                .SetProperty(o => o.CancelledByUserId, o => o.CancelledByUserId ?? userId), cancellationToken) > 0;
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
        var since = DateTime.UtcNow - ShiftWindow;
        return await db.Orders.AsNoTracking().Include(o => o.Lines.OrderBy(l => l.LineIndex))
            .Where(o => o.BusinessId == businessId && o.BranchId == branchId && o.ReceivedAtUtc > since
                && o.DeliveredAtUtc == null && o.CancelledAtUtc == null)
            .OrderBy(o => o.TakenAtUtc).ThenBy(o => o.Id)
            .ToListAsync(cancellationToken);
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
