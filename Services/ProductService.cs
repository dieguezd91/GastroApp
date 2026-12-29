using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

/// <summary>
/// Latest recipe unit cost (cost per portion) for a product and whether the product's saved cost has drifted from it.
/// <see cref="ProductCost"/> is null when the product has no saved cost.
/// </summary>
public sealed record RecipeCostDrift(decimal RecipeCost, decimal? ProductCost, bool HasDrift, bool HasUnknownCost = false);

public class ProductService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private DataStorageService _storage => _getStorage();

    public ProductService(DataStorageService storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
    }

    [ActivatorUtilitiesConstructor]
    public ProductService(ITenantStorageAccessor storageAccessor)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
    }

    public List<Product> GetAll()
    {
        using var workspace = _storage.EnterScope();
        return _storage.Products.ToList();
    }

    public List<Recipe> GetAvailableRecipes()
    {
        using var workspace = _storage.EnterScope();
        return _storage.Recipes.ToList();
    }

    public Product? GetById(int id)
    {
        using var workspace = _storage.EnterScope();
        return _storage.Products.FirstOrDefault(p => p.Id == id);
    }

    public void Add(Product product)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        ValidateCategory(product.CategoryId);
        ValidateRecipe(product.RecipeId);
        ValidateVatRate(product.VatRate);
        ValidatePrices(product);
        product.Description = CleanDescription(product.Description);
        product.OptionGroups = ProductOptionRules.CloneGroups(product.OptionGroups);
        product.Id = _storage.GetNextProductId();
        _storage.Products.Add(product);
        _storage.SaveToFile();
    }

    public void Update(Product product)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        var existing = GetById(product.Id);
        if (existing != null)
        {
            ValidateCategory(product.CategoryId);
            ValidateRecipe(product.RecipeId);
            ValidateVatRate(product.VatRate);
            ValidatePrices(product);
            var description = CleanDescription(product.Description);
            existing.Name = product.Name;
            existing.Price = product.Price;
            existing.Cost = product.Cost;
            existing.CategoryId = product.CategoryId;
            existing.RecipeId = product.RecipeId;
            existing.IsActive = product.IsActive;
            existing.VatRate = product.VatRate;
            existing.Description = description;
            existing.HiddenFromMenu = product.HiddenFromMenu;
            existing.SoldIn = product.SoldIn;
            existing.TakeawayPrice = product.TakeawayPrice;
            existing.OptionGroups = ProductOptionRules.CloneGroups(product.OptionGroups);
            _storage.SaveToFile();
        }
    }

    private static void ValidatePrices(Product product)
    {
        if (product.SoldIn == ProductPlace.OnlyInStore) product.TakeawayPrice = null;
        if (product.TakeawayPrice <= 0m) throw new InvalidOperationException("El precio para retiro y envío tiene que ser mayor a cero.");
        ProductOptionRules.ValidateOptionGroups(product.Price, product.OptionGroups);
        if (product.TakeawayPrice is { } takeaway) ProductOptionRules.ValidateOptionGroups(takeaway, product.OptionGroups);
    }

    private static string? CleanDescription(string? description)
    {
        var text = description?.Trim();
        if (text?.Length > Product.MaxDescriptionLength)
            throw new InvalidOperationException($"La descripción admite hasta {Product.MaxDescriptionLength} caracteres.");
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static void ValidateVatRate(decimal vatRate)
    {
        if (!FiscalRules.IsValidVatRate(vatRate))
            throw new InvalidOperationException("Elegí una alícuota de IVA válida para el producto.");
    }

    public void Delete(int id)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        var product = GetById(id);
        if (product != null)
        {
            _storage.Products.Remove(product);
            _storage.SaveToFile();
        }
    }

    private void ValidateCategory(int? categoryId)
    {
        if (categoryId.HasValue && !_storage.ProductCategories.Any(c => c.Id == categoryId.Value))
            throw new ArgumentException("La categoría seleccionada no existe.", nameof(categoryId));
    }

    private void ValidateRecipe(int? recipeId)
    {
        if (recipeId.HasValue && !_storage.Recipes.Any(r => r.Id == recipeId.Value))
            throw new ArgumentException("La receta seleccionada no existe.", nameof(recipeId));
    }

    // ---- Recipe cost sync (S9 / P10): linked RecipeId takes precedence; exact product name fallback only when unlinked ----

    /// <summary>
    /// Read-only. The recipe whose <c>Name</c> equals the product name (ordinal, first match) supplies the unit cost
    /// (<see cref="Recipe.UnitCost"/> = total cost / yield, i.e. cost per portion). Returns null without a matching
    /// recipe or when that recipe has no calculated (positive) unit cost. Costs drift when they differ at cent precision.
    /// </summary>
    public RecipeCostDrift? GetRecipeCostDrift(Product product)
    {
        using var workspace = _storage.EnterScope();
        var recipe = ResolveRecipe(product);
        if (recipe is not { UnitCost: > 0m }) return null;

        var saved = product.Cost;
        var hasDrift = saved == null || Cents(saved.Value) != Cents(recipe.UnitCost);
        return new RecipeCostDrift(recipe.UnitCost, saved, hasDrift, recipe.HasUnknownCost);
    }

    public bool HasRecipeWithUnknownCost(Product product)
    {
        using var workspace = _storage.EnterScope();
        return ResolveRecipe(product)?.HasUnknownCost == true;
    }

    /// <summary>
    /// Sets only <see cref="Product.Cost"/> to the recipe unit cost and saves. Throws, leaving state untouched, when the
    /// actor (if given) is not a live administrator, the product does not exist, or it has no recipe with a calculated cost.
    /// </summary>
    public Product SyncCostFromRecipe(int productId, User? actor = null)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        if (actor != null) _storage.RequireLivePermission(actor, Permission.ManageCatalog);
        var product = GetById(productId) ?? throw new InvalidOperationException("El producto no existe.");
        var recipeCost = FindRecipeUnitCost(product)
            ?? throw new InvalidOperationException("El producto no tiene una receta con costo calculado.");

        product.Cost = recipeCost;
        _storage.SaveToFile();
        return product;
    }

    private Recipe? ResolveRecipe(Product product)
    {
        return product.RecipeId.HasValue
            ? _storage.Recipes.FirstOrDefault(r => r.Id == product.RecipeId.Value)
            : _storage.Recipes.FirstOrDefault(r => r.Name == product.Name);
    }

    private decimal? FindRecipeUnitCost(Product product)
    {
        var recipe = ResolveRecipe(product);
        return recipe is { UnitCost: > 0m } ? recipe.UnitCost : null;
    }

    private static decimal Cents(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    private static readonly decimal[] AllowedRoundingSteps = [0m, 10m, 50m, 100m, 500m, 1000m];

    public IReadOnlyList<BulkPricePreviewItem> PreviewBulkPriceUpdate(BulkPriceUpdateRequest request)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        return BuildBulkPricePreview(request);
    }

    public BulkPriceUpdateResult ApplyBulkPriceUpdate(BulkPriceUpdateRequest request, User? actor = null)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        if (actor != null) _storage.RequireLivePermission(actor, Permission.ManageCatalog);

        var preview = BuildBulkPricePreview(request);
        if (preview.Count == 0)
        {
            throw new InvalidOperationException("No hay productos que coincidan con el filtro seleccionado.");
        }

        if (preview.Any(item => item.NewPrice <= 0m || item.NewTakeawayPrice <= 0m))
        {
            throw new InvalidOperationException("El porcentaje y redondeo elegidos dejan al menos un producto con precio menor o igual a cero.");
        }

        var byId = _storage.Products.ToDictionary(p => p.Id);
        foreach (var item in preview)
        {
            if (byId.TryGetValue(item.ProductId, out var product))
            {
                product.Price = item.NewPrice;
                product.TakeawayPrice = item.NewTakeawayPrice;
            }
        }

        _storage.SaveToFile();
        return new BulkPriceUpdateResult(preview.Count, preview);
    }

    private List<BulkPricePreviewItem> BuildBulkPricePreview(BulkPriceUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Percentage == 0m)
        {
            throw new InvalidOperationException("Ingresá un porcentaje distinto de 0%.");
        }

        if (request.Percentage <= -95m || request.Percentage > 1000m)
        {
            throw new InvalidOperationException("El porcentaje debe estar entre -95% y +1000%.");
        }

        if (!AllowedRoundingSteps.Contains(request.RoundingStep))
        {
            throw new InvalidOperationException("El paso de redondeo seleccionado no es válido.");
        }

        if (request.CategoryScope == BulkPriceCategoryScope.SpecificCategory)
        {
            if (!request.CategoryId.HasValue || !_storage.ProductCategories.Any(c => c.Id == request.CategoryId.Value))
            {
                throw new InvalidOperationException("Elegí una categoría válida.");
            }
        }

        var categoryNames = _storage.ProductCategories.ToDictionary(c => c.Id, c => c.Name);
        var factor = 1m + (request.Percentage / 100m);
        decimal Adjusted(decimal price) => request.RoundingStep == 0m
            ? Math.Round(price * factor, 2, MidpointRounding.AwayFromZero)
            : Math.Round(price * factor / request.RoundingStep, 0, MidpointRounding.AwayFromZero) * request.RoundingStep;

        var matched = _storage.Products.Where(p =>
            (!request.OnlyActive || p.IsActive) &&
            request.CategoryScope switch
            {
                BulkPriceCategoryScope.All => true,
                BulkPriceCategoryScope.SpecificCategory => p.CategoryId == request.CategoryId,
                BulkPriceCategoryScope.Uncategorized => !p.CategoryId.HasValue,
                _ => throw new InvalidOperationException("Alcance de categoría inválido.")
            });

        var result = new List<BulkPricePreviewItem>();
        foreach (var product in matched)
        {
            var newPrice = Adjusted(product.Price);

            var categoryName = product.CategoryId.HasValue && categoryNames.TryGetValue(product.CategoryId.Value, out var name)
                ? name
                : "Sin categoría";

            decimal? currentMargin = product.Cost is > 0m && product.Price > 0m
                ? Math.Round((product.Price - product.Cost.Value) / product.Price * 100m, 1, MidpointRounding.AwayFromZero)
                : null;
            decimal? newMargin = product.Cost is > 0m && newPrice > 0m
                ? Math.Round((newPrice - product.Cost.Value) / newPrice * 100m, 1, MidpointRounding.AwayFromZero)
                : null;

            result.Add(new BulkPricePreviewItem(
                product.Id,
                product.Name,
                categoryName,
                product.Price,
                newPrice,
                product.Cost,
                currentMargin,
                newMargin,
                product.TakeawayPrice,
                product.TakeawayPrice is { } takeaway ? Adjusted(takeaway) : null));
        }

        return result;
    }
}
