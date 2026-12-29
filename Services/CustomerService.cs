using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Who orders by phone and what they ordered.</summary>
public class CustomerService(ITenantStorageAccessor storageAccessor, PostgresCustomerStore customers)
{
    public const int PageSize = 50;

    /// <summary>The ones whose name, phone or address contains the text, the latest to order first.</summary>
    public Task<IReadOnlyList<Customer>> SearchAsync(string? text, User? actor, CancellationToken cancellationToken = default) =>
        customers.SearchAsync(BusinessOf(actor), text?.Trim() ?? string.Empty, PageSize, cancellationToken);

    /// <summary>The last orders of a customer, in any branch, and how much they ordered in all.</summary>
    public Task<CustomerHistory> GetHistoryAsync(int customerId, User? actor, CancellationToken cancellationToken = default) =>
        customers.GetHistoryAsync(BusinessOf(actor), customerId, PageSize, cancellationToken);

    private int BusinessOf(User? actor)
    {
        var storage = storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        return storage.RequireLivePermission(actor, Permission.SellPos).BusinessId;
    }
}
