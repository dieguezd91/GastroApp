using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

public class RecipeService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private readonly InvoiceService? _invoiceService;
    private DataStorageService _storage => _getStorage();

    public RecipeService(DataStorageService storage, InvoiceService invoiceService)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
        _invoiceService = invoiceService;
    }

    [ActivatorUtilitiesConstructor]
    public RecipeService(ITenantStorageAccessor storageAccessor)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
    }

    public List<Recipe> GetAll()
    {
        using var workspace = _storage.EnterScope();
        return _storage.Recipes.ToList();
    }

    public Recipe? GetById(int id)
    {
        using var workspace = _storage.EnterScope();
        return _storage.Recipes.FirstOrDefault(r => r.Id == id);
    }

    public List<Recipe> GetAvailableSubRecipes(int? excludeRecipeId = null)
    {
        using var workspace = _storage.EnterScope();
        return _storage.Recipes
            .Where(r => r != null && (!excludeRecipeId.HasValue || (r.Id != excludeRecipeId.Value && !DependsOn(r, excludeRecipeId.Value))))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<Recipe> GetRecipesUsingIngredient(int ingredientId)
    {
        using var workspace = _storage.EnterScope();
        var result = new List<Recipe>();
        foreach (var recipe in _storage.Recipes)
        {
            if (recipe != null && UsesIngredient(recipe, ingredientId, new HashSet<int>()))
                result.Add(recipe);
        }
        return result;
    }

    public RecipeCostDiagnostics GetCostDiagnostics(Recipe recipe)
    {
        using var workspace = _storage.EnterScope();
        ArgumentNullException.ThrowIfNull(recipe);
        var reasons = new List<string>();
        var visiting = new HashSet<int>();
        if (recipe.Id > 0) visiting.Add(recipe.Id);

        foreach (var line in recipe.Ingredients ?? [])
        {
            if (line == null) continue;
            var ingredient = _storage.Ingredients.FirstOrDefault(i => i.Id == line.IngredientId);
            var label = !string.IsNullOrWhiteSpace(line.IngredientName)
                ? line.IngredientName
                : ingredient?.Name ?? IngredientService.DeletedName(line.IngredientId);

            if (ingredient == null)
            {
                reasons.Add($"Ingrediente no disponible: {label}");
                continue;
            }
            if (!UnitConverter.AreCompatible(line.Unit, ingredient.Unit))
            {
                reasons.Add($"Unidad incompatible en {label} ({line.Unit} vs {ingredient.Unit})");
                continue;
            }
            var lastPrice = _invoiceService != null
                ? _invoiceService.GetLastPriceForIngredient(line.IngredientId)
                : InvoiceService.GetLastPriceForIngredient(_storage, line.IngredientId);
            if (!lastPrice.HasValue || lastPrice.Value <= 0m)
            {
                reasons.Add($"Sin precio de factura: {label}");
            }
        }

        foreach (var sub in recipe.SubRecipes ?? [])
        {
            if (sub == null) continue;
            var child = _storage.Recipes.FirstOrDefault(r => r.Id == sub.SubRecipeId);
            var label = !string.IsNullOrWhiteSpace(sub.SubRecipeName)
                ? sub.SubRecipeName
                : child?.Name ?? $"Subreceta #{sub.SubRecipeId}";
            if (child == null)
            {
                reasons.Add($"Subreceta no disponible: {label}");
                continue;
            }
            if (!visiting.Add(child.Id))
            {
                reasons.Add($"Referencia circular en subreceta: {label}");
                continue;
            }
            EvaluateRecipeCost(child, visiting, out _, out var childUnitCost, out var childUnknown);
            visiting.Remove(child.Id);

            if (childUnknown || childUnitCost <= 0m)
            {
                reasons.Add($"Subreceta con costo desconocido: {child.Name}");
            }
        }

        return new RecipeCostDiagnostics(reasons.Count > 0, reasons.Count, reasons);
    }

    public void Add(Recipe recipe)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        ArgumentNullException.ThrowIfNull(recipe);
        ValidateRecipeGraph(recipe, existingRecipeId: null);

        recipe.Id = _storage.GetNextRecipeId();
        recipe.CreatedAt = BusinessClock.Now;
        foreach (var ing in recipe.Ingredients) ing.RecipeId = recipe.Id;
        foreach (var sub in recipe.SubRecipes) sub.RecipeId = recipe.Id;

        // Calcular costos antes de guardar
        CalculateCosts(recipe);

        _storage.Recipes.Add(recipe);
        _storage.SaveToFile();
    }

    public void Update(Recipe recipe)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        ArgumentNullException.ThrowIfNull(recipe);
        var existing = GetById(recipe.Id);
        if (existing != null)
        {
            ValidateRecipeGraph(recipe, existing.Id);

            existing.Name = recipe.Name;
            if (_storage.Ingredients.FirstOrDefault(i => i.RecipeId == existing.Id) is { } stock) stock.Name = recipe.Name;
            existing.Yield = recipe.Yield;
            existing.WastePercent = recipe.WastePercent;
            existing.Ingredients = recipe.Ingredients;
            existing.SubRecipes = recipe.SubRecipes;
            foreach (var ing in existing.Ingredients) ing.RecipeId = existing.Id;
            foreach (var sub in existing.SubRecipes) sub.RecipeId = existing.Id;

            // Recalcular costos de la receta y de cualquier receta padre que la use como subreceta
            CalculateCosts(existing);
            RecalculateDependentsOf(existing.Id);

            _storage.SaveToFile();
        }
    }

    public void Delete(int id)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        var recipe = GetById(id);
        if (recipe != null)
        {
            if (_storage.Products.Any(p => p.RecipeId == id))
                throw new InvalidOperationException("No se puede eliminar una receta asociada a productos; desvinculala primero.");

            var parentNames = _storage.Recipes
                .Where(r => r != null && r.Id != id && r.SubRecipes != null && r.SubRecipes.Any(sr => sr.SubRecipeId == id))
                .Select(r => string.IsNullOrWhiteSpace(r.Name) ? $"#{r.Id}" : r.Name)
                .Distinct()
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            if (parentNames.Count > 0)
                throw new InvalidOperationException($"No se puede eliminar la receta porque es usada como subreceta en: {string.Join(", ", parentNames)}.");

            var stock = _storage.Ingredients.FirstOrDefault(i => i.RecipeId == id);
            if (stock?.IsActive == true)
                throw new InvalidOperationException("No se puede eliminar: se elabora con anticipación y tiene stock propio. Quitáselo primero.");
            if (stock != null) stock.RecipeId = null;

            _storage.Recipes.Remove(recipe);
            _storage.SaveToFile();
        }
    }

    // Calcular costos de una receta usando últimos precios de facturas, merma y subrecetas
    public void CalculateCosts(Recipe recipe)
    {
        using var workspace = _storage.EnterScope();
        ArgumentNullException.ThrowIfNull(recipe);
        recipe.Ingredients ??= new();
        recipe.SubRecipes ??= new();

        var visiting = new HashSet<int>();
        if (recipe.Id > 0) visiting.Add(recipe.Id);

        EvaluateRecipeInto(recipe, visiting, out var totalCost, out var unitCost, out var hasUnknownCost);

        // Guardar costo anterior para comparación
        var previousCost = recipe.LastCalculatedCost;

        // Actualizar costos actuales
        recipe.TotalCost = totalCost;
        recipe.UnitCost = unitCost;
        recipe.HasUnknownCost = hasUnknownCost;

        // Calcular indicador basado en variación porcentual
        if (previousCost > 0)
        {
            // Hay un costo previo: calcular variación
            var variation = Math.Abs(recipe.UnitCost - previousCost) / previousCost;

            recipe.CostIndicator = variation switch
            {
                >= 0.30m => "red",      // Variación >= 30%
                >= 0.10m => "yellow",   // Variación >= 10% y < 30%
                _ => "green"            // Variación < 10%
            };
        }
        else
        {
            // Primera vez o costo previo era 0: verde por defecto
            recipe.CostIndicator = "green";
        }

        // Actualizar referencia para próximo cálculo
        recipe.LastCalculatedCost = recipe.UnitCost;
        recipe.LastCalculatedAt = BusinessClock.Now;
    }

    // Recalcular costos de todas las recetas en orden topológico (subrecetas antes que recetas padre)
    public void RecalculateAllCosts()
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        using var workspace = _storage.EnterScope();
        foreach (var recipe in TopologicalOrder(_storage.Recipes))
        {
            CalculateCosts(recipe);
        }
        _storage.SaveToFile();
    }

    private void ValidateRecipeGraph(Recipe recipe, int? existingRecipeId)
    {
        recipe.Ingredients ??= new();
        recipe.SubRecipes ??= new();

        RecipeCostMath.ValidateWastePercent(recipe.WastePercent, "La merma de la receta");

        foreach (var ing in recipe.Ingredients)
        {
            if (ing == null) throw new InvalidOperationException("La línea de ingrediente es inválida.");
            RecipeCostMath.ValidateWastePercent(ing.WastePercent, "La merma del ingrediente");
        }

        var seenSubRecipes = new HashSet<int>();
        foreach (var sub in recipe.SubRecipes)
        {
            if (sub == null) throw new InvalidOperationException("La línea de subreceta es inválida.");
            if (sub.Quantity <= 0m)
                throw new InvalidOperationException("La cantidad de porciones de cada subreceta debe ser mayor a cero.");
            RecipeCostMath.ValidateWastePercent(sub.WastePercent, "La merma de la subreceta");
            if (!seenSubRecipes.Add(sub.SubRecipeId))
                throw new InvalidOperationException("No se puede repetir la misma subreceta.");
            if (existingRecipeId.HasValue && sub.SubRecipeId == existingRecipeId.Value)
                throw new InvalidOperationException("Una receta no puede incluirse a sí misma como subreceta.");

            var target = _storage.Recipes.FirstOrDefault(r => r.Id == sub.SubRecipeId)
                ?? throw new InvalidOperationException("La subreceta seleccionada no existe.");
            if (existingRecipeId.HasValue && DependsOn(target, existingRecipeId.Value))
                throw new InvalidOperationException("No se puede agregar esta subreceta porque genera una referencia circular.");

            sub.SubRecipeName = target.Name;
        }
    }

    private bool DependsOn(Recipe source, int targetRecipeId) =>
        DependsOn(source, targetRecipeId, new HashSet<int>());

    private bool DependsOn(Recipe source, int targetRecipeId, HashSet<int> visited)
    {
        if (source.Id == targetRecipeId) return true;
        if (source.Id > 0 && !visited.Add(source.Id)) return false;

        foreach (var sub in source.SubRecipes ?? [])
        {
            if (sub == null) continue;
            if (sub.SubRecipeId == targetRecipeId) return true;
            var child = _storage.Recipes.FirstOrDefault(r => r.Id == sub.SubRecipeId);
            if (child != null && DependsOn(child, targetRecipeId, visited)) return true;
        }
        return false;
    }

    private bool UsesIngredient(Recipe recipe, int ingredientId, HashSet<int> visited)
    {
        if (recipe.Id > 0 && !visited.Add(recipe.Id)) return false;
        if (recipe.Ingredients?.Any(i => i != null && i.IngredientId == ingredientId) == true) return true;

        foreach (var sub in recipe.SubRecipes ?? [])
        {
            if (sub == null) continue;
            var child = _storage.Recipes.FirstOrDefault(r => r.Id == sub.SubRecipeId);
            if (child != null && UsesIngredient(child, ingredientId, visited)) return true;
        }
        return false;
    }

    private void RecalculateDependentsOf(int recipeId)
    {
        foreach (var candidate in TopologicalOrder(_storage.Recipes))
        {
            if (candidate.Id != recipeId && DependsOn(candidate, recipeId))
            {
                CalculateCosts(candidate);
            }
        }
    }

    private static List<Recipe> TopologicalOrder(IEnumerable<Recipe> recipes)
    {
        var list = recipes.Where(r => r != null).ToList();
        var byId = list.ToDictionary(r => r.Id);
        var ordered = new List<Recipe>(list.Count);
        var state = new Dictionary<int, int>(); // 1 = visiting, 2 = visited

        void Visit(Recipe r)
        {
            if (state.TryGetValue(r.Id, out var s))
            {
                if (s != 0) return;
            }
            state[r.Id] = 1;
            foreach (var sub in r.SubRecipes ?? [])
            {
                if (sub != null && byId.TryGetValue(sub.SubRecipeId, out var child) && !state.ContainsKey(child.Id))
                    Visit(child);
            }
            state[r.Id] = 2;
            ordered.Add(r);
        }

        foreach (var r in list)
        {
            if (!state.ContainsKey(r.Id)) Visit(r);
        }

        return ordered;
    }

    private void EvaluateRecipeCost(Recipe target, HashSet<int> visiting, out decimal totalCost, out decimal unitCost, out bool hasUnknownCost)
    {
        totalCost = 0m;
        hasUnknownCost = false;

        foreach (var ingredient in target.Ingredients ?? [])
        {
            if (ingredient == null) continue;
            var lineCost = EvaluateIngredientLine(ingredient, out _, out _, out var lineUnknown);
            if (lineUnknown) hasUnknownCost = true;
            totalCost += lineCost;
        }

        foreach (var sub in target.SubRecipes ?? [])
        {
            if (sub == null) continue;
            var subCost = EvaluateSubRecipeLine(sub, visiting, out _, out var subUnknown);
            if (subUnknown) hasUnknownCost = true;
            totalCost += subCost;
        }

        var effectiveYield = target.WastePercent is >= 0m and < 100m
            ? RecipeCostMath.EffectiveYield(target.Yield, target.WastePercent)
            : Math.Max(target.Yield, 1);
        unitCost = effectiveYield > 0m ? totalCost / effectiveYield : 0m;
    }

    private void EvaluateRecipeInto(Recipe recipe, HashSet<int> visiting, out decimal totalCost, out decimal unitCost, out bool hasUnknownCost)
    {
        totalCost = 0m;
        hasUnknownCost = false;

        foreach (var ingredient in recipe.Ingredients)
        {
            var subtotal = EvaluateIngredientLine(ingredient, out var unitPrice, out _, out var lineUnknown);
            ingredient.UnitPrice = unitPrice;
            ingredient.Subtotal = subtotal;
            ingredient.HasUnknownCost = lineUnknown;
            if (lineUnknown) hasUnknownCost = true;
            totalCost += subtotal;
        }

        foreach (var sub in recipe.SubRecipes)
        {
            var subtotal = EvaluateSubRecipeLine(sub, visiting, out var subUnitCost, out var subUnknown);
            var child = _storage.Recipes.FirstOrDefault(r => r.Id == sub.SubRecipeId);
            if (child != null) sub.SubRecipeName = child.Name;
            sub.UnitCost = subUnitCost;
            sub.Subtotal = subtotal;
            sub.HasUnknownCost = subUnknown;
            if (subUnknown) hasUnknownCost = true;
            totalCost += subtotal;
        }

        var effectiveYield = recipe.WastePercent is >= 0m and < 100m
            ? RecipeCostMath.EffectiveYield(recipe.Yield, recipe.WastePercent)
            : Math.Max(recipe.Yield, 1);
        unitCost = effectiveYield > 0m ? totalCost / effectiveYield : 0m;
    }

    private decimal EvaluateIngredientLine(RecipeIngredient ingredient, out decimal unitPrice, out decimal grossQty, out bool hasUnknownCost)
    {
        unitPrice = 0m;
        grossQty = ingredient.Quantity;
        hasUnknownCost = false;

        var lastPrice = _invoiceService != null
            ? _invoiceService.GetLastPriceForIngredient(ingredient.IngredientId)
            : InvoiceService.GetLastPriceForIngredient(_storage, ingredient.IngredientId);

        if (lastPrice == null || lastPrice.Value <= 0m)
        {
            hasUnknownCost = true;
            return 0m;
        }

        var ingredientInfo = _storage.Ingredients.FirstOrDefault(i => i.Id == ingredient.IngredientId);
        if (ingredientInfo == null)
        {
            hasUnknownCost = true;
            return 0m;
        }

        if (!UnitConverter.AreCompatible(ingredient.Unit, ingredientInfo.Unit))
        {
            hasUnknownCost = true;
            return 0m;
        }

        var netWithWaste = ingredient.WastePercent is >= 0m and < 100m
            ? RecipeCostMath.ApplyWaste(ingredient.Quantity, ingredient.WastePercent)
            : ingredient.Quantity;
        var convertedQuantity = UnitConverter.Convert(netWithWaste, ingredient.Unit, ingredientInfo.Unit);
        if (convertedQuantity == null)
        {
            hasUnknownCost = true;
            return 0m;
        }

        grossQty = netWithWaste;
        unitPrice = lastPrice.Value;
        return convertedQuantity.Value * lastPrice.Value;
    }

    private decimal EvaluateSubRecipeLine(RecipeSubRecipe sub, HashSet<int> visiting, out decimal childUnitCost, out bool hasUnknownCost)
    {
        childUnitCost = 0m;
        hasUnknownCost = false;

        var child = _storage.Recipes.FirstOrDefault(r => r.Id == sub.SubRecipeId);
        if (child == null || !visiting.Add(child.Id))
        {
            hasUnknownCost = true;
            return 0m;
        }

        EvaluateRecipeCost(child, visiting, out _, out childUnitCost, out var childUnknown);
        visiting.Remove(child.Id);

        if (childUnknown || childUnitCost <= 0m)
        {
            hasUnknownCost = true;
        }

        var grossPortions = sub.WastePercent is >= 0m and < 100m
            ? RecipeCostMath.ApplyWaste(sub.Quantity, sub.WastePercent)
            : sub.Quantity;
        return grossPortions * childUnitCost;
    }
}
