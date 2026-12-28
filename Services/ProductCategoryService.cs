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
        .Select(c => new ProductCategory { Id = c.Id, Name = c.Name })
        .ToList();
    }

    public ProductCategory? GetById(int id)
    {
        using var workspace = _storage.EnterScope();
        var category = _storage.ProductCategories.FirstOrDefault(c => c.Id == id);
        return category == null ? null : new ProductCategory { Id = category.Id, Name = category.Name };
    }

    public void Add(ProductCategory category)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        var name = ValidateName(category.Name);
        category.Id = _storage.GetNextProductCategoryId();
        category.Name = name;
        _storage.ProductCategories.Add(new ProductCategory { Id = category.Id, Name = name });
        _storage.SaveToFile();
    }

    public void Update(ProductCategory category)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        var existing = _storage.ProductCategories.FirstOrDefault(c => c.Id == category.Id);
        if (existing == null) return;

        var name = ValidateName(category.Name, category.Id);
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
