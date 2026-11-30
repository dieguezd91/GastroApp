using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

// Owner of the active business's own fiscal data.
public class BusinessSettingsService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private readonly RecipeService _recipeService;
    private DataStorageService _storage => _getStorage();

    public BusinessSettingsService(DataStorageService storage, RecipeService recipeService)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
        _recipeService = recipeService;
    }

    [ActivatorUtilitiesConstructor]
    public BusinessSettingsService(ITenantStorageAccessor storageAccessor, RecipeService recipeService)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
        _recipeService = recipeService;
    }

    // Null until an admin configures it; invoices cannot be registered meanwhile.
    public TaxCondition? TaxCondition => _storage.BusinessSettings.TaxCondition;

    // The condition changes the cost of factura A purchases (S6), so stored recipe costs are recalculated and saved.
    public void SetTaxCondition(TaxCondition condition, User? actor)
    {
        _storageAccessor?.RequireModuleAccess();
        _storage.RequireLiveAdmin(actor);
        if (!Enum.IsDefined(condition))
            throw new InvalidOperationException("Elegí una condición frente al IVA válida.");

        _storage.BusinessSettings.TaxCondition = condition;
        _recipeService.RecalculateAllCosts();
    }
}
