using System.Globalization;
using System.Text;
using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

/// <summary>Read-only purchasing analytics, supplier price history, price/margin alerts, and suggested purchase orders (M16/M14).</summary>
public class PurchasingIntelligenceService
{
    private static readonly CultureInfo ArCulture = CultureInfo.GetCultureInfo("es-AR");

    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private readonly IngredientService _ingredientService;
    private readonly RecipeService _recipeService;
    private DataStorageService _storage => _getStorage();

    public PurchasingIntelligenceService(
        DataStorageService storage,
        IngredientService ingredientService,
        RecipeService recipeService)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(ingredientService);
        ArgumentNullException.ThrowIfNull(recipeService);
        _getStorage = () => storage;
        _ingredientService = ingredientService;
        _recipeService = recipeService;
    }

    [ActivatorUtilitiesConstructor]
    public PurchasingIntelligenceService(
        ITenantStorageAccessor storageAccessor,
        IngredientService ingredientService,
        RecipeService recipeService)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        ArgumentNullException.ThrowIfNull(ingredientService);
        ArgumentNullException.ThrowIfNull(recipeService);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
        _ingredientService = ingredientService;
        _recipeService = recipeService;
    }

    public IReadOnlyList<SupplierPriceEntry> GetSupplierPriceHistory(int? ingredientId = null, int? supplierId = null)
    {
        using var workspace = _storage.EnterScope();
        var businessCondition = _storage.BusinessSettings.TaxCondition;
        var suppliersById = _storage.Suppliers.Where(s => s != null).ToDictionary(s => s.Id);
        var ingredientsById = _storage.Ingredients.Where(i => i != null).ToDictionary(i => i.Id);

        var chronological = _storage.Invoices
            .Where(inv => inv != null && inv.Status == InvoiceStatus.Active)
            .OrderBy(inv => inv.Date)
            .ThenBy(inv => inv.Id)
            .SelectMany(inv => (inv.Items ?? [])
                .Where(item => item != null
                    && (!ingredientId.HasValue || item.IngredientId == ingredientId.Value)
                    && (!supplierId.HasValue || inv.SupplierId == supplierId.Value))
                .Select(item => (Invoice: inv, Item: item)))
            .ToList();

        var lastPriceByPair = new Dictionary<(int IngredientId, int SupplierId), decimal>();
        var entries = new List<SupplierPriceEntry>(chronological.Count);

        foreach (var (inv, item) in chronological)
        {
            var unitCost = FiscalRules.UnitCost(inv, item, businessCondition);
            var key = (item.IngredientId, inv.SupplierId);
            decimal? previous = lastPriceByPair.TryGetValue(key, out var prev) ? prev : null;
            decimal? changePercent = previous.HasValue && previous.Value > 0m
                ? Math.Round((unitCost - previous.Value) / previous.Value * 100m, 2, MidpointRounding.AwayFromZero)
                : null;
            lastPriceByPair[key] = unitCost;

            var supplierName = suppliersById.TryGetValue(inv.SupplierId, out var supplier)
                ? supplier.Name
                : "Sin proveedor";
            var ingredientName = ingredientsById.TryGetValue(item.IngredientId, out var ing)
                ? ing.Name
                : (!string.IsNullOrWhiteSpace(item.IngredientName) ? item.IngredientName : IngredientService.DeletedName(item.IngredientId));
            var unit = ing?.Unit ?? item.Unit;

            entries.Add(new SupplierPriceEntry(
                inv.Id,
                inv.Date,
                inv.InvoiceNumber ?? string.Empty,
                inv.SupplierId,
                supplierName,
                item.IngredientId,
                ingredientName,
                unit,
                item.Quantity,
                unitCost,
                previous,
                changePercent,
                inv.Type));
        }

        return entries
            .OrderByDescending(e => e.Date)
            .ThenByDescending(e => e.InvoiceId)
            .ToList();
    }

    public IReadOnlyList<SupplierIngredientPriceSummary> GetSupplierPriceComparison(int? ingredientId = null, int? supplierId = null)
    {
        // Compute across all suppliers for the ingredient(s) first so IsBestPrice reflects all active suppliers.
        var allEntries = GetSupplierPriceHistory(ingredientId, supplierId: null);
        if (allEntries.Count == 0) return Array.Empty<SupplierIngredientPriceSummary>();

        var grouped = allEntries
            .GroupBy(e => (e.IngredientId, e.SupplierId))
            .Select(g =>
            {
                var orderedNewestFirst = g.OrderByDescending(x => x.Date).ThenByDescending(x => x.InvoiceId).ToList();
                var latest = orderedNewestFirst[0];
                var previous = orderedNewestFirst.Count > 1 ? orderedNewestFirst[1].UnitCost : (decimal?)null;
                decimal? changePct = previous.HasValue && previous.Value > 0m
                    ? Math.Round((latest.UnitCost - previous.Value) / previous.Value * 100m, 2, MidpointRounding.AwayFromZero)
                    : null;

                return new
                {
                    latest.IngredientId,
                    latest.IngredientName,
                    latest.Unit,
                    latest.SupplierId,
                    latest.SupplierName,
                    LatestUnitCost = latest.UnitCost,
                    LatestDate = latest.Date,
                    PreviousUnitCost = previous,
                    ChangePercent = changePct,
                    MinUnitCost = orderedNewestFirst.Min(x => x.UnitCost),
                    MaxUnitCost = orderedNewestFirst.Max(x => x.UnitCost),
                    InvoiceCount = orderedNewestFirst.Count
                };
            })
            .ToList();

        var bestPriceByIngredient = grouped
            .Where(x => x.LatestUnitCost > 0m)
            .GroupBy(x => x.IngredientId)
            .ToDictionary(g => g.Key, g => g.Min(x => x.LatestUnitCost));

        return grouped
            .Where(x => !supplierId.HasValue || x.SupplierId == supplierId.Value)
            .Select(x => new SupplierIngredientPriceSummary(
                x.IngredientId,
                x.IngredientName,
                x.Unit,
                x.SupplierId,
                x.SupplierName,
                x.LatestUnitCost,
                x.LatestDate,
                x.PreviousUnitCost,
                x.ChangePercent,
                x.MinUnitCost,
                x.MaxUnitCost,
                x.InvoiceCount,
                IsBestPrice: bestPriceByIngredient.TryGetValue(x.IngredientId, out var best) && x.LatestUnitCost == best))
            .OrderBy(s => s.IngredientName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(s => s.LatestUnitCost)
            .ThenBy(s => s.SupplierName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<PriceIncreaseAlert> GetPriceIncreaseAlerts(decimal thresholdPercent = 10m, decimal targetMarginPercent = 30m)
    {
        using var workspace = _storage.EnterScope();
        var businessCondition = _storage.BusinessSettings.TaxCondition;
        var suppliersById = _storage.Suppliers.Where(s => s != null).ToDictionary(s => s.Id);
        var activeInvoices = _storage.Invoices
            .Where(inv => inv != null && inv.Status == InvoiceStatus.Active)
            .OrderBy(inv => inv.Date)
            .ThenBy(inv => inv.Id)
            .ToList();

        var alerts = new List<PriceIncreaseAlert>();
        foreach (var ingredient in _storage.Ingredients.Where(i => i != null && i.IsActive))
        {
            var history = activeInvoices
                .SelectMany(inv => (inv.Items ?? [])
                    .Where(item => item != null && item.IngredientId == ingredient.Id)
                    .Select(item => (Invoice: inv, Cost: FiscalRules.UnitCost(inv, item, businessCondition))))
                .ToList();

            if (history.Count < 2) continue;

            var latest = history[^1];
            var previous = history[^2];
            if (previous.Cost <= 0m) continue;

            var increasePct = Math.Round((latest.Cost - previous.Cost) / previous.Cost * 100m, 2, MidpointRounding.AwayFromZero);
            if (increasePct < thresholdPercent) continue;

            var affectedRecipes = _recipeService.GetRecipesUsingIngredient(ingredient.Id);
            var affectedRecipeNames = affectedRecipes
                .Select(r => r.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            var affectedRecipeIds = affectedRecipes.Select(r => r.Id).ToHashSet();
            var lowMarginProducts = FindLowMarginProducts(targetMarginPercent, r => affectedRecipeIds.Contains(r.Id));

            var supplierName = suppliersById.TryGetValue(latest.Invoice.SupplierId, out var supplier)
                ? supplier.Name
                : "Sin proveedor";

            alerts.Add(new PriceIncreaseAlert(
                ingredient.Id,
                ingredient.Name,
                ingredient.Unit,
                latest.Invoice.Id,
                latest.Invoice.Date,
                latest.Invoice.SupplierId,
                supplierName,
                previous.Cost,
                latest.Cost,
                increasePct,
                affectedRecipeNames,
                lowMarginProducts));
        }

        return alerts
            .OrderByDescending(a => a.IncreasePercent)
            .ThenBy(a => a.IngredientName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<MarginErosionProduct> GetLowMarginProductsFromRecipes(decimal targetMarginPercent = 30m)
    {
        using var workspace = _storage.EnterScope();
        return FindLowMarginProducts(targetMarginPercent, _ => true);
    }

    public SuggestedPurchaseOrder BuildSuggestedPurchaseOrder(
        int consumptionDays = 7,
        int targetCoverageDays = 7,
        DateTime? asOf = null)
    {
        using var workspace = _storage.EnterScope();
        if (consumptionDays <= 0)
            throw new InvalidOperationException("El período de consumo debe ser mayor a cero.");
        if (targetCoverageDays <= 0)
            throw new InvalidOperationException("Los días de cobertura objetivo deben ser mayores a cero.");

        var to = (asOf ?? BusinessClock.Today).Date;
        var from = to.AddDays(-(consumptionDays - 1));
        var businessCondition = _storage.BusinessSettings.TaxCondition;
        var suppliersById = _storage.Suppliers.Where(s => s != null).ToDictionary(s => s.Id);
        var activeInvoices = _storage.Invoices
            .Where(inv => inv != null && inv.Status == InvoiceStatus.Active)
            .ToList();

        var items = new List<SuggestedPurchaseItem>();

        // What is prepared here is not bought.
        foreach (var ingredient in _storage.Ingredients.Where(i => i != null && i.IsActive && i.RecipeId == null))
        {
            var recentConsumption = _ingredientService.GetConsumption(ingredient.Id, from, to);
            var avgDaily = recentConsumption / consumptionDays;
            var projectedNeed = avgDaily * targetCoverageDays;
            var minStock = Math.Max(0m, ingredient.MinStock);
            var targetStock = minStock + projectedNeed;

            var belowMin = minStock > 0m && ingredient.CurrentStock <= minStock;
            var belowProjected = projectedNeed > 0m && ingredient.CurrentStock < projectedNeed;
            var negativeStock = ingredient.CurrentStock < 0m;

            if (!negativeStock && !belowMin && !belowProjected) continue;
            if (targetStock <= ingredient.CurrentStock) continue;

            var deficit = targetStock - ingredient.CurrentStock;
            var suggestedQty = RoundSuggestedQuantity(deficit, ingredient.Unit);
            if (suggestedQty <= 0m) continue;

            var (usualSupplierId, usualSupplierName, estimatedUnitCost) = ResolveUsualSupplierAndCost(
                ingredient.Id,
                activeInvoices,
                suppliersById,
                businessCondition);

            decimal? estimatedSubtotal = estimatedUnitCost.HasValue
                ? Math.Round(suggestedQty * estimatedUnitCost.Value, 2, MidpointRounding.AwayFromZero)
                : null;

            var reason = negativeStock
                ? "Stock negativo"
                : belowMin && belowProjected
                    ? "Bajo mínimo y consumo"
                    : belowMin
                        ? "Bajo mínimo"
                        : "Por consumo reciente";

            items.Add(new SuggestedPurchaseItem(
                ingredient.Id,
                ingredient.Name,
                ingredient.Unit,
                ingredient.CurrentStock,
                ingredient.MinStock,
                recentConsumption,
                avgDaily,
                projectedNeed,
                targetStock,
                suggestedQty,
                usualSupplierId,
                usualSupplierName,
                estimatedUnitCost,
                estimatedSubtotal,
                reason));
        }

        var groups = items
            .GroupBy(i => (i.UsualSupplierId, i.UsualSupplierName))
            .Select(g =>
            {
                var orderedItems = g
                    .OrderBy(i => i.CurrentStock <= 0m ? 0 : 1)
                    .ThenBy(i => i.IngredientName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                var estimatedTotal = orderedItems.Where(i => i.EstimatedSubtotal.HasValue).Sum(i => i.EstimatedSubtotal!.Value);
                var hasUnknownPrices = orderedItems.Any(i => !i.EstimatedUnitCost.HasValue);

                return new SuggestedPurchaseSupplierGroup(
                    g.Key.UsualSupplierId,
                    g.Key.UsualSupplierName,
                    orderedItems,
                    estimatedTotal,
                    hasUnknownPrices);
            })
            .OrderBy(g => g.SupplierId.HasValue ? 0 : 1)
            .ThenBy(g => g.SupplierName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        return new SuggestedPurchaseOrder(
            to,
            consumptionDays,
            targetCoverageDays,
            groups,
            items.Count,
            groups.Sum(g => g.EstimatedTotal));
    }

    public string FormatSupplierOrderText(
        SuggestedPurchaseSupplierGroup group,
        DateTime date,
        IReadOnlyDictionary<int, decimal>? quantityOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(group);
        var sb = new StringBuilder();
        sb.AppendLine($"Pedido de compra sugerido - {group.SupplierName} ({date:dd/MM/yyyy})");
        foreach (var item in group.Items)
        {
            var qty = quantityOverrides != null && quantityOverrides.TryGetValue(item.IngredientId, out var over) && over > 0m
                ? over
                : item.SuggestedQuantity;
            var qtyText = qty.ToString("0.##", ArCulture);
            sb.AppendLine($"- {item.IngredientName}: {qtyText} {item.Unit}");
        }
        return sb.ToString().TrimEnd();
    }

    public string FormatSuggestedOrderCsv(
        SuggestedPurchaseOrder order,
        IReadOnlyDictionary<int, decimal>? quantityOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(order);
        var sb = new StringBuilder();
        sb.AppendLine("Proveedor;Ingrediente;Unidad;Stock actual;Stock minimo;Consumo periodo;Cantidad sugerida;Costo unitario estimado;Subtotal estimado;Motivo");

        foreach (var group in order.Groups)
        {
            foreach (var item in group.Items)
            {
                var qty = quantityOverrides != null && quantityOverrides.TryGetValue(item.IngredientId, out var over) && over > 0m
                    ? over
                    : item.SuggestedQuantity;
                decimal? subtotal = item.EstimatedUnitCost.HasValue
                    ? Math.Round(qty * item.EstimatedUnitCost.Value, 2, MidpointRounding.AwayFromZero)
                    : null;

                sb.AppendLine(string.Join(';',
                    EscapeCsv(group.SupplierName),
                    EscapeCsv(item.IngredientName),
                    EscapeCsv(item.Unit),
                    FormatCsvDecimal(item.CurrentStock),
                    FormatCsvDecimal(item.MinStock),
                    FormatCsvDecimal(item.RecentConsumption),
                    FormatCsvDecimal(qty),
                    item.EstimatedUnitCost.HasValue ? FormatCsvDecimal(item.EstimatedUnitCost.Value) : string.Empty,
                    subtotal.HasValue ? FormatCsvDecimal(subtotal.Value) : string.Empty,
                    EscapeCsv(item.Reason)));
            }
        }

        return sb.ToString();
    }

    private IReadOnlyList<MarginErosionProduct> FindLowMarginProducts(decimal targetMarginPercent, Func<Recipe, bool> recipePredicate)
    {
        var list = new List<MarginErosionProduct>();
        foreach (var product in _storage.Products.Where(p => p != null && p.IsActive && p.Price > 0m))
        {
            var recipe = ResolveRecipe(product);
            if (recipe == null || recipe.UnitCost <= 0m || !recipePredicate(recipe)) continue;

            var marginPct = Math.Round((product.Price - recipe.UnitCost) / product.Price * 100m, 2, MidpointRounding.AwayFromZero);
            if (marginPct < targetMarginPercent)
            {
                list.Add(new MarginErosionProduct(
                    product.Id,
                    product.Name,
                    product.Price,
                    recipe.UnitCost,
                    marginPct,
                    recipe.Id,
                    recipe.Name));
            }
        }

        return list
            .OrderBy(p => p.MarginPercent)
            .ThenBy(p => p.ProductName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private Recipe? ResolveRecipe(Product product)
    {
        return product.RecipeId.HasValue
            ? _storage.Recipes.FirstOrDefault(r => r.Id == product.RecipeId.Value)
            : _storage.Recipes.FirstOrDefault(r => r.Name == product.Name);
    }

    private (int? SupplierId, string SupplierName, decimal? EstimatedUnitCost) ResolveUsualSupplierAndCost(
        int ingredientId,
        List<Invoice> activeInvoices,
        Dictionary<int, Supplier> suppliersById,
        TaxCondition? businessCondition)
    {
        var supplierLines = activeInvoices
            .Where(inv => suppliersById.ContainsKey(inv.SupplierId))
            .SelectMany(inv => (inv.Items ?? [])
                .Where(item => item != null && item.IngredientId == ingredientId)
                .Select(item => (Invoice: inv, Item: item)))
            .ToList();

        if (supplierLines.Count == 0)
        {
            var fallback = InvoiceService.GetLastPriceForIngredient(_storage, ingredientId);
            return (null, "Sin proveedor habitual", fallback);
        }

        var usualGroup = supplierLines
            .GroupBy(x => x.Invoice.SupplierId)
            .OrderByDescending(g => g.Select(x => x.Invoice.Id).Distinct().Count())
            .ThenByDescending(g => g.Max(x => x.Invoice.Date))
            .ThenByDescending(g => g.Max(x => x.Invoice.Id))
            .First();

        var supplier = suppliersById[usualGroup.Key];
        var latestLine = usualGroup
            .OrderByDescending(x => x.Invoice.Date)
            .ThenByDescending(x => x.Invoice.Id)
            .First();
        var unitCost = FiscalRules.UnitCost(latestLine.Invoice, latestLine.Item, businessCondition);

        return (supplier.Id, supplier.Name, unitCost);
    }

    private static decimal RoundSuggestedQuantity(decimal quantity, string unit)
    {
        if (quantity <= 0m) return 0m;
        var normalized = (unit ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is "unidad" or "u" or "gr" or "ml")
        {
            return Math.Ceiling(quantity);
        }
        return Math.Ceiling(quantity * 100m) / 100m;
    }

    private static string FormatCsvDecimal(decimal value) =>
        value.ToString("0.##", ArCulture);

    private static string EscapeCsv(string? value)
    {
        var text = value ?? string.Empty;
        if (text.Contains(';') || text.Contains('"') || text.Contains('\n') || text.Contains('\r'))
        {
            return $"\"{text.Replace("\"", "\"\"")}\"";
        }
        return text;
    }
}
