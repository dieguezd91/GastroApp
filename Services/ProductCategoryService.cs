using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

public class ProductCategoryService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private DataStorageService _storage => _getStorage();

    public ProductCategoryService(DataStorageService storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
    }

    [ActivatorUtilitiesConstructor]
    public ProductCategoryService(ITenantStorageAccessor storageAccessor)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
    }

    // Copias para que las ediciones pasen por la validación del servicio.
    public List<ProductCategory> GetAll()
    {
        using var workspace = _storage.EnterScope();
        return _storage.ProductCategories
        .Select(Copy)
        .ToList();
    }

    public ProductCategory? GetById(int id)
    {
        using var workspace = _storage.EnterScope();
        var category = _storage.ProductCategories.FirstOrDefault(c => c.Id == id);
        return category == null ? null : Copy(category);
    }

    public void Add(ProductCategory category)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        var name = ValidateName(category.Name);
        category.Id = _storage.GetNextProductCategoryId();
        category.Name = name;
        var added = new ProductCategory { Id = category.Id, Name = name };
        SetPreparation(added, category);
        _storage.ProductCategories.Add(added);
        _storage.SaveToFile();
    }

    public void Update(ProductCategory category)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        var existing = _storage.ProductCategories.FirstOrDefault(c => c.Id == category.Id);
        if (existing == null) return;

        var name = ValidateName(category.Name, category.Id);
        SetPreparation(existing, category);
        existing.Name = name;
        _storage.SaveToFile();
    }

    public void Delete(int id)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        var category = _storage.ProductCategories.FirstOrDefault(c => c.Id == id);
        if (category == null) return;

        if (_storage.Products.Any(p => p.CategoryId == id))
            throw new InvalidOperationException("No se puede eliminar una categoría con productos asignados.");

        _storage.ProductCategories.Remove(category);
        _storage.SaveToFile();
    }

    private static ProductCategory Copy(ProductCategory c) =>
        new() { Id = c.Id, Name = c.Name, PreparationArea = c.PreparationArea, SkipsPreparation = c.SkipsPreparation };

    private void SetPreparation(ProductCategory target, ProductCategory source)
    {
        var area = string.IsNullOrWhiteSpace(source.PreparationArea) || source.SkipsPreparation ? null : source.PreparationArea.Trim();
        var areas = (_storage.BusinessSettings.Operational ?? new()).PreparationAreas;
        target.PreparationArea = area == null
            ? null
            : areas.FirstOrDefault(a => string.Equals(a, area, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"El área de preparación «{area}» no existe.");
        target.SkipsPreparation = source.SkipsPreparation;
    }

    private string ValidateName(string? name, int? excludedId = null)
    {
        var trimmedName = name?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
            throw new ArgumentException("El nombre de la categoría es obligatorio.", nameof(name));

        if (_storage.ProductCategories.Any(c => c.Id != excludedId
            && string.Equals(c.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Ya existe una categoría con ese nombre.");

        return trimmedName;
    }
}
