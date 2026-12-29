using System.Security.Cryptography;
using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>The menu that the customers read with a QR code, without a login. It can only be read.</summary>
public class PublicMenuService(IDbContextFactory<GastroDbContext> database, ITenantStorageAccessor storageAccessor, TenantWorkspaceRegistry? registry = null)
{
    private const int CodeLength = 10;
    // Without letters and digits that look alike.
    private const string CodeAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    /// <summary>Null when nobody publishes a menu at that address, or its plan is not active.</summary>
    public async Task<PublicMenu?> FindAsync(string? code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(code) || code.Length > Branch.MaxPublicMenuCodeLength) return null;
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        var branch = await db.Branches.AsNoTracking().Include(b => b.Business)
            .FirstOrDefaultAsync(b => b.PublicMenuCode == code && b.IsActive, cancellationToken);
        if (branch is null || !PlanAccessService.IsPlanActive(branch.Business)) return null;
        var storage = registry?.GetOrLoadWorkspace(branch.BusinessId, branch.Id) ?? storageAccessor.GetCurrent();
        return Build(storage, branch.Business!.Name);
    }

    public async Task<string?> GetCodeAsync(User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var businessId = RequireActor(actor);
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        return await db.Branches.Where(b => b.Id == branchId && b.BusinessId == businessId).Select(b => b.PublicMenuCode).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>Publishes the menu at a new address; the previous one stops working.</summary>
    public async Task<string> PublishAsync(User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var code = RandomNumberGenerator.GetString(CodeAlphabet, CodeLength);
        await SetCodeAsync(actor, branchId, code, cancellationToken);
        return code;
    }

    public Task UnpublishAsync(User? actor, int branchId, CancellationToken cancellationToken = default) => SetCodeAsync(actor, branchId, null, cancellationToken);

    private async Task SetCodeAsync(User? actor, int branchId, string? code, CancellationToken cancellationToken)
    {
        var businessId = RequireActor(actor);
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        var changed = await db.Branches.Where(b => b.Id == branchId && b.BusinessId == businessId)
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.PublicMenuCode, code), cancellationToken);
        if (changed == 0) throw new InvalidOperationException("No encontramos la sucursal.");
    }

    private int RequireActor(User? actor)
    {
        storageAccessor.RequireModuleAccess(AppModule.PosAndCash);
        var storage = storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        return storage.RequireLivePermission(actor, Permission.ManageFiscalSettings).BusinessId;
    }

    private static PublicMenu Build(DataStorageService storage, string businessName)
    {
        var accessor = new Workspace(storage);
        var sales = new SaleService(accessor, new RecipeService(accessor), new IngredientService(accessor));
        using var workspace = storage.EnterScope();
        var settings = storage.BusinessSettings.Operational ?? new();
        var categories = storage.ProductCategories.ToDictionary(c => c.Id, c => c.Name);
        var sections = storage.Products.Where(p => p is { IsActive: true, HiddenFromMenu: false } && p.IsSoldIn(takeaway: false))
            .GroupBy(p => p.CategoryId is int id ? categories.GetValueOrDefault(id) : null)
            .OrderBy(g => g.Key == null).ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new PublicMenuSection(g.Key ?? "Otros", g.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(p => new PublicMenuItem(p.Name, p.Description, p.Price, CanSell(sales, p), OptionsOf(p))).ToList()))
            .ToList();
        return new PublicMenu(string.IsNullOrWhiteSpace(settings.CommercialName) ? businessName : settings.CommercialName.Trim(), settings.Address.Trim(), settings.Phone.Trim(), sections);
    }

    // The rule of the point of sale for one unit.
    private static bool CanSell(SaleService sales, Product product) =>
        sales.ValidateStock([new SaleItem { ProductId = product.Id, ProductName = product.Name, Quantity = 1 }]).IsValid;

    private static List<PublicMenuOptions> OptionsOf(Product product) => product.OptionGroups.OrderBy(g => g.SortOrder).ThenBy(g => g.Name)
        .Select(g => new PublicMenuOptions(g.Name, g.Options.Where(o => o.IsActive).OrderBy(o => o.SortOrder).ThenBy(o => o.Name).Select(o => (o.Name, o.PriceDelta)).ToList()))
        .Where(g => g.Items.Count > 0).ToList();

    private sealed class Workspace(DataStorageService storage) : ITenantStorageAccessor
    {
        public DataStorageService GetCurrent() => storage;

        // Only reads, and the plan was already checked.
        public void RequireModuleAccess(AppModule? requiredModule = null) { }
    }
}
