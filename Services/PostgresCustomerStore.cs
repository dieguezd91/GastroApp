using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Customers of the whole business, whatever branch they order from.</summary>
public class PostgresCustomerStore(IDbContextFactory<GastroDbContext> dbFactory)
{
    public async Task<Customer?> FindAsync(int businessId, string phoneKey, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.BusinessId == businessId && c.PhoneKey == phoneKey, cancellationToken);
    }

    /// <summary>Adds the customer or brings the stored one up to date, and returns its id. A pickup keeps the address it had.</summary>
    public async Task<int> SaveAsync(Customer customer, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var stored = await db.Customers.FirstOrDefaultAsync(c => c.BusinessId == customer.BusinessId && c.PhoneKey == customer.PhoneKey, cancellationToken);
            if (stored == null) db.Customers.Add(stored = new Customer { BusinessId = customer.BusinessId, PhoneKey = customer.PhoneKey });
            (stored.Name, stored.Phone) = (customer.Name, customer.Phone);
            // Correcting an old order does not make it the last one.
            if (customer.LastOrderAtUtc > stored.LastOrderAtUtc) stored.LastOrderAtUtc = customer.LastOrderAtUtc;
            if (customer.Address != null)
                (stored.Address, stored.AddressNotes, stored.Zone) = (customer.Address, customer.AddressNotes, customer.Zone);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return stored.Id;
            }
            catch (DbUpdateException) when (attempt == 1)
            {
                // Another branch added the same phone at the same time: the second attempt finds it.
            }
        }
    }

    public async Task<IReadOnlyList<Customer>> SearchAsync(int businessId, string text, int limit, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.Customers.AsNoTracking().Where(c => c.BusinessId == businessId);
        if (text.Length > 0)
        {
            var lower = text.ToLowerInvariant();
            // "11 5555-44" finds the phone however it was written; a text with letters is not a phone.
            var digits = text.Any(char.IsLetter) ? string.Empty : new string(text.Where(char.IsAsciiDigit).ToArray());
            var key = digits.Length > 10 ? digits[^10..] : digits.TrimStart('0');
            query = query.Where(c => c.Name.ToLower().Contains(lower) || (c.Address != null && c.Address.ToLower().Contains(lower))
                || (key != string.Empty && c.PhoneKey.Contains(key)));
        }
        return await query.OrderByDescending(c => c.LastOrderAtUtc).ThenBy(c => c.Id).Take(limit).ToListAsync(cancellationToken);
    }

    public async Task<CustomerHistory> GetHistoryAsync(int businessId, int customerId, int limit, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var orders = db.Orders.AsNoTracking().Where(o => o.BusinessId == businessId
            && db.TableAccounts.Any(a => a.Id == o.AccountId && a.BusinessId == businessId && a.CustomerId == customerId));
        var last = await orders.Include(o => o.Lines.OrderBy(l => l.LineIndex)).OrderByDescending(o => o.Id).Take(limit).ToListAsync(cancellationToken);
        // What was added to an order belongs to it.
        return new CustomerHistory(last, await orders.Where(o => o.CancelledAtUtc == null).Select(o => o.AccountId).Distinct().CountAsync(cancellationToken));
    }
}
