using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Stores each order once, however many times the device sends it.</summary>
public class PostgresOrderStore
{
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
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        db.Orders.Add(order);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return order;
        }
        catch (DbUpdateException)
        {
            if (await FindAsync(order.BusinessId, order.ClientOrderId, cancellationToken) is { } stored) return stored;
            throw;
        }
    }

    /// <summary>Latest orders the user took or delivered.</summary>
    public async Task<IReadOnlyList<Order>> GetRecentAsync(int businessId, int branchId, int userId, int count,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Orders.AsNoTracking().Include(o => o.Lines.OrderBy(l => l.LineIndex))
            .Where(o => o.BusinessId == businessId && o.BranchId == branchId && (o.TakenByUserId == userId || o.SentByUserId == userId))
            .OrderByDescending(o => o.Id)
            .Take(count)
            .ToListAsync(cancellationToken);
    }
}
