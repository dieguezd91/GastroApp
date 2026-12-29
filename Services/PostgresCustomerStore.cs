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
            (stored.Name, stored.Phone, stored.LastOrderAtUtc) = (customer.Name, customer.Phone, customer.LastOrderAtUtc);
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
}
