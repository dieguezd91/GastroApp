using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

// A requested change of stock before validation. Quantity is signed; Unit null means the ingredient unit.
internal sealed class StockMovementRequest
{
    public int IngredientId { get; init; }
    public StockMovementType Type { get; init; }
    public decimal Quantity { get; init; }
    public string? Unit { get; init; }
    public string? Reason { get; init; }
    public WasteCategory? WasteCategory { get; init; }
    public int? SaleId { get; init; }
    public int? RefundId { get; init; }
    public int? InvoiceId { get; init; }
    public int? StockCountId { get; init; }
    public int? OrderLineId { get; init; }
    public int? ProductionOrderId { get; init; }
    /// <summary>For what already happened in the kitchen: refusing it would only hide the difference.</summary>
    public bool AllowNegativeStock { get; init; }
}

// A fully validated batch. Nothing is changed until IngredientService.Commit; the creator may still set
// the origin links that only exist after its own validation (for example the new sale or refund ID).
internal sealed class StockMovementBatch
{
    public List<StockMovement> Movements { get; } = new();
    internal List<(Ingredient Ingredient, decimal Stock)> Finals { get; } = new();
}

public class IngredientService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private readonly InvoiceService? _invoiceService;
    private DataStorageService _storage => _getStorage();

    public IngredientService(DataStorageService storage, InvoiceService invoiceService)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
        _invoiceService = invoiceService;
    }

    [ActivatorUtilitiesConstructor]
    public IngredientService(ITenantStorageAccessor storageAccessor)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
    }

    public List<Ingredient> GetAll()
    {
        using var workspace = _storage.EnterScope();
        return _storage.Ingredients.ToList();
    }

    public List<Ingredient> GetActive()
    {
        using var workspace = _storage.EnterScope();
        return _storage.Ingredients.Where(i => i.IsActive).ToList();
    }

    public Ingredient? GetById(int id)
    {
        using var workspace = _storage.EnterScope();
        return _storage.Ingredients.FirstOrDefault(i => i.Id == id);
    }

    // Historical records keep the ID of an ingredient that was deleted later; screens show this label for it
    // (unless the record stores a name of its own).
    public static string DeletedName(int id) => $"Ingrediente eliminado (#{id})";

    // The live name, or the deleted-ingredient label.
    public string DisplayName(int id) => GetById(id)?.Name ?? DeletedName(id);

    // A new ingredient is created without stock: stock only enters through purchases (invoice receipts), manual
    // adjustments, waste and physical counts. A non-zero CurrentStock is rejected so no opening balance is recorded.
    public void Add(Ingredient ingredient, User? actor = null)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        lock (_storage.SyncRoot)
            AddCore(ingredient, actor);
    }

    private void AddCore(Ingredient ingredient, User? actor)
    {
        if (actor != null)
        {
            var live = _storage.FindLiveUser(actor)
                ?? throw new UnauthorizedAccessException("Se requiere un usuario vigente para crear ingredientes.");
            if (!RolePermissions.HasPermission(live.Role, Permission.ManageStock))
                throw new UnauthorizedAccessException("Se requiere un usuario administrador vigente.");
        }
        if (ingredient.CurrentStock != 0m)
            throw new InvalidOperationException("Un ingrediente nuevo se crea sin stock: el stock ingresa con las facturas de compra.");

        ingredient.Id = _storage.GetNextIngredientId();
        _storage.Ingredients.Add(ingredient);
        _storage.SaveToFile();
    }

    // Stock is never edited here: it only changes through the ledger (S6). The unit is frozen once the
    // ingredient has stock or any movement, because recipes, invoices and the ledger count in that unit (S13).
    public void Update(Ingredient ingredient)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        lock (_storage.SyncRoot)
            UpdateCore(ingredient);
    }

    private void UpdateCore(Ingredient ingredient)
    {
        var existing = GetById(ingredient.Id);
        if (existing != null)
        {
            if (!string.Equals(existing.Unit, ingredient.Unit, StringComparison.Ordinal)
                && (existing.CurrentStock != 0m || HasMovements(existing.Id)))
                throw new InvalidOperationException("No se puede cambiar la unidad de un ingrediente con stock o movimientos.");
            if (existing.RecipeId != null && (existing.Name, existing.Unit, existing.IsActive) != (ingredient.Name, ingredient.Unit, ingredient.IsActive))
                throw new InvalidOperationException("Este stock es de una receta que se elabora en el local. Cambiá el nombre desde Recetas, o dejá de elaborarla desde Producción.");
            existing.Name = ingredient.Name;
            existing.Unit = ingredient.Unit;
            existing.IsActive = ingredient.IsActive;
            existing.MinStock = ingredient.MinStock;
            _storage.SaveToFile();
        }
    }

    // ---- Commands (Admin only, with a mandatory reason) ----

    // Sets the stock to newStock and records the difference. A negative target and a no-op are rejected.
    public StockMovement AdjustStock(int ingredientId, decimal newStock, string? reason, User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        lock (_storage.SyncRoot)
            return AdjustStockCore(ingredientId, newStock, reason, actor);
    }

    private StockMovement AdjustStockCore(int ingredientId, decimal newStock, string? reason, User? actor)
    {
        var admin = _storage.RequireLivePermission(actor, Permission.ManageStock);
        var ingredient = GetById(ingredientId)
            ?? throw new InvalidOperationException("El ingrediente no existe.");
        if (newStock < 0m)
            throw new InvalidOperationException("El stock no puede ser negativo.");
        if (string.IsNullOrWhiteSpace(reason))
            throw new InvalidOperationException("Debe indicar el motivo del ajuste de stock.");
        var delta = Difference(newStock, ingredient.CurrentStock);
        if (delta == 0m)
            throw new InvalidOperationException("El nuevo stock es igual al actual; no hay nada que ajustar.");

        return Apply(new[]
        {
            new StockMovementRequest { IngredientId = ingredientId, Type = StockMovementType.Adjustment, Quantity = delta, Reason = reason }
        }, admin)[0];
    }

    // Waste (merma) in the ingredient unit: positive quantity, not above the current stock, with category and reason.
    public StockMovement RegisterWaste(int ingredientId, decimal quantity, WasteCategory category, string? reason, User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        lock (_storage.SyncRoot)
            return RegisterWasteCore(ingredientId, quantity, category, reason, actor);
    }

    private StockMovement RegisterWasteCore(int ingredientId, decimal quantity, WasteCategory category, string? reason, User? actor)
    {
        var admin = _storage.RequireLivePermission(actor, Permission.ManageStock);
        _ = GetById(ingredientId) ?? throw new InvalidOperationException("El ingrediente no existe.");
        if (quantity <= 0m)
            throw new InvalidOperationException("La cantidad de la merma debe ser positiva.");

        return Apply(new[]
        {
            new StockMovementRequest { IngredientId = ingredientId, Type = StockMovementType.Waste, Quantity = -quantity,
                Reason = reason, WasteCategory = category }
        }, admin)[0];
    }

    // Confirms a physical count: each line with a difference becomes a CountAdjustment linked to stockCountId.
    // All lines are validated first and applied together; lines without difference create no movement.
    public IReadOnlyList<StockMovement> ApplyCountAdjustments(int stockCountId,
        IEnumerable<StockCountAdjustment>? adjustments, User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        lock (_storage.SyncRoot)
            return ApplyCountAdjustmentsCore(stockCountId, adjustments, actor);
    }

    private IReadOnlyList<StockMovement> ApplyCountAdjustmentsCore(int stockCountId,
        IEnumerable<StockCountAdjustment>? adjustments, User? actor)
    {
        var admin = _storage.RequireLivePermission(actor, Permission.ManageStock);
        if (stockCountId <= 0)
            throw new InvalidOperationException("El conteo es inválido.");
        var lines = adjustments?.ToList()
            ?? throw new InvalidOperationException("Debe indicar al menos una línea de conteo.");
        if (lines.Count == 0)
            throw new InvalidOperationException("Debe indicar al menos una línea de conteo.");

        var seen = new HashSet<int>();
        var requests = new List<StockMovementRequest>();
        foreach (var line in lines)
        {
            if (line == null)
                throw new InvalidOperationException("La línea de conteo es inválida.");
            if (!seen.Add(line.IngredientId))
                throw new InvalidOperationException("No se puede repetir un ingrediente en el conteo.");
            var ingredient = GetById(line.IngredientId)
                ?? throw new InvalidOperationException("El ingrediente no existe.");
            if (line.CountedStock < 0m)
                throw new InvalidOperationException("El stock contado no puede ser negativo.");
            if (line.ExpectedStock.HasValue && line.ExpectedStock.Value != ingredient.CurrentStock)
                throw new InvalidOperationException($"El stock de {ingredient.Name} cambió desde que se inició el conteo.");
            var delta = Difference(line.CountedStock, ingredient.CurrentStock);
            if (delta == 0m) continue;
            requests.Add(new StockMovementRequest { IngredientId = ingredient.Id, Type = StockMovementType.CountAdjustment,
                Quantity = delta, Reason = line.Reason, StockCountId = stockCountId });
        }

        return requests.Count == 0 ? Array.Empty<StockMovement>() : Apply(requests, admin);
    }

    // ---- Queries (detached copies, never mutate) ----

    // Newest first (Date, then Id descending). Unknown ingredients yield an empty list.
    public List<StockMovement> GetMovements(int ingredientId, StockMovementFilter? filter = null) =>
        QueryMovements(m => m.IngredientId == ingredientId, filter);

    // Every movement of the ledger, including those of ingredients that no longer exist. Same order and filter.
    public List<StockMovement> GetAllMovements(StockMovementFilter? filter = null) => QueryMovements(_ => true, filter);

    // IDs that have movements but no ingredient (deleted later), ascending: the ledger keeps their history.
    public List<int> GetDeletedIngredientIdsWithHistory()
    {
        using var workspace = _storage.EnterScope();
        var live = _storage.Ingredients.Where(i => i != null).Select(i => i.Id).ToHashSet();
        return _storage.StockMovements.Where(m => m != null && !live.Contains(m.IngredientId))
            .Select(m => m.IngredientId).Distinct().OrderBy(id => id).ToList();
    }

    private List<StockMovement> QueryMovements(Func<StockMovement, bool> scope, StockMovementFilter? filter)
    {
        using var workspace = _storage.EnterScope();
        var types = filter?.Types is { Count: > 0 } selected ? selected.ToHashSet() : null;
        return _storage.StockMovements
            .Where(m => m != null && scope(m) && (types == null || types.Contains(m.Type))
                && InDayRange(m.Date, filter?.From, filter?.To))
            .OrderByDescending(m => m.Date).ThenByDescending(m => m.Id)
            .Select(m => m.Clone()).ToList();
    }

    public bool HasMovements(int ingredientId)
    {
        using var workspace = _storage.EnterScope();
        return _storage.StockMovements.Any(m => m != null && m.IngredientId == ingredientId);
    }

    // Net quantity consumed by sales and by preparing in advance (minus what was returned) over the calendar days
    // from..to inclusive, in the ingredient unit and never negative. Waste and adjustments are not consumption.
    public decimal GetConsumption(int ingredientId, DateTime from, DateTime to)
    {
        using var workspace = _storage.EnterScope();
        var net = _storage.StockMovements
            .Where(m => m != null && m.IngredientId == ingredientId && InDayRange(m.Date, from, to)
                && (m.Type is StockMovementType.SaleConsumption or StockMovementType.SaleCancellationReturn
                    or StockMovementType.RefundReturn or StockMovementType.ProductionConsumption
                    || m is { Type: StockMovementType.ProductionReversal, Quantity: > 0m }))
            .Sum(m => m.Quantity);
        return Math.Max(0m, -net);
    }

    private static bool InDayRange(DateTime date, DateTime? from, DateTime? to) =>
        (from == null || date.Date >= from.Value.Date) && (to == null || date.Date <= to.Value.Date);

    // Ingredients and alerts for the stock overview (S5). Only active ingredients are listed: out of stock
    // (stock <= 0) and below minimum (0 < stock <= MinStock). Coverage estimates how many days the stock lasts
    // at the net sale consumption of the last `days` calendar days ending on asOf (default today). Ordered by
    // level, then shortest coverage first (unknown last), then name. Read-only.
    public List<StockAlert> GetStockAlerts(int days = 7, DateTime? asOf = null)
    {
        using var workspace = _storage.EnterScope();
        if (days <= 0)
            throw new InvalidOperationException("El período debe ser mayor a cero.");
        var to = (asOf ?? BusinessClock.Today).Date;
        var from = to.AddDays(-(days - 1));

        var alerts = new List<StockAlert>();
        foreach (var ingredient in _storage.Ingredients.Where(i => i != null && i.IsActive))
        {
            var level = ingredient.CurrentStock <= 0m ? StockAlertLevel.OutOfStock
                : ingredient.CurrentStock <= ingredient.MinStock ? StockAlertLevel.BelowMinimum
                : (StockAlertLevel?)null;
            if (level == null) continue;
            var consumption = GetConsumption(ingredient.Id, from, to);
            alerts.Add(new StockAlert
            {
                IngredientId = ingredient.Id, Name = ingredient.Name, Unit = ingredient.Unit,
                CurrentStock = ingredient.CurrentStock, MinStock = ingredient.MinStock, Level = level.Value,
                Days = days, RecentConsumption = consumption, CoverageDays = Coverage(ingredient.CurrentStock, consumption, days)
            });
        }
        return alerts.OrderBy(a => a.Level)
            .ThenBy(a => a.CoverageDays.HasValue ? 0 : 1).ThenBy(a => a.CoverageDays ?? 0m)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(a => a.IngredientId).ToList();
    }

    private static decimal? Coverage(decimal stock, decimal consumption, int days)
    {
        if (consumption <= 0m) return null;
        if (stock <= 0m) return 0m;
        try { return checked(stock * days) / consumption; }
        catch (OverflowException) { return null; }
    }

    // History never blocks a deletion: movements, invoice lines and sale consumption snapshots are kept exactly as
    // they are, and the screens that show them fall back to the stored name or "Ingrediente eliminado (#id)".
    // Only a current recipe that uses the ingredient rejects it, naming the recipes; nothing changes then.
    // IDs are never reused (monotonic counter), so a later ingredient cannot inherit that history.
    // An unknown ingredient stays a no-op.
    public void Delete(int id)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        lock (_storage.SyncRoot)
            DeleteCore(id);
    }

    private void DeleteCore(int id)
    {
        var ingredient = GetById(id);
        if (ingredient == null) return;

        var recipeNames = _storage.Recipes
            .Where(r => r != null && r.Ingredients?.Any(i => i != null && i.IngredientId == id) == true)
            .Select(r => string.IsNullOrWhiteSpace(r.Name) ? $"#{r.Id}" : r.Name)
            .Distinct().OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (recipeNames.Count == 1)
            throw new InvalidOperationException($"No se puede eliminar: lo usa la receta {recipeNames[0]}. Quitalo de esa receta primero.");
        if (recipeNames.Count > 1)
            throw new InvalidOperationException($"No se puede eliminar: lo usan las recetas {string.Join(", ", recipeNames)}. Quitalo de esas recetas primero.");

        // Without it the sales would take the ingredients again. Stopping its production needs a balance of zero and nothing on the list.
        if (ingredient is { RecipeId: not null, IsActive: true })
            throw new InvalidOperationException("No se puede eliminar: es el stock de una receta que se elabora en el local. Dejá de elaborarla desde Producción primero.");

        _storage.Ingredients.Remove(ingredient);
        _storage.SaveToFile();
    }

    // Obtener último precio conocido desde facturas
    public decimal? GetLastPrice(int ingredientId)
    {
        using var workspace = _storage.EnterScope();
        return _invoiceService != null
            ? _invoiceService.GetLastPriceForIngredient(ingredientId)
            : InvoiceService.GetLastPriceForIngredient(_storage, ingredientId);
    }

    // ---- The single mutation path for CurrentStock ----

    private static decimal Difference(decimal target, decimal current)
    {
        try { return checked(target - current); }
        catch (OverflowException) { throw new InvalidOperationException("La diferencia de stock supera el límite permitido."); }
    }

    private IReadOnlyList<StockMovement> Apply(IReadOnlyList<StockMovementRequest> requests, User? actor)
    {
        var batch = Prepare(requests, actor, BusinessClock.Now);
        Commit(batch);
        _storage.SaveToFile();
        return batch.Movements.Select(m => m.Clone()).ToList();
    }

    // Validates every request against the running balance of its ingredient and builds the movements, with no
    // mutation. Rejects: unknown ingredient, incompatible unit, zero or wrongly signed quantity, missing
    // reason/category, overflow, exhausted IDs, and a decrease below zero. Increases are never rejected for
    // the resulting balance, so a restore or receipt can always repair a legacy negative balance.
    internal StockMovementBatch Prepare(IReadOnlyList<StockMovementRequest> requests, User? actor, DateTime date)
    {
        var batch = new StockMovementBatch();
        if (requests == null || requests.Count == 0) return batch;
        _storage.EnsureStockMovementCapacity(requests.Count);

        var running = new Dictionary<int, (Ingredient Ingredient, decimal Stock)>();
        foreach (var request in requests)
        {
            if (request == null || !Enum.IsDefined(typeof(StockMovementType), request.Type))
                throw new InvalidOperationException("El movimiento de stock es inválido.");
            var ingredient = _storage.Ingredients.FirstOrDefault(i => i != null && i.Id == request.IngredientId)
                ?? throw new InvalidOperationException("El ingrediente no existe.");

            decimal quantity;
            try
            {
                quantity = request.Unit == null ? request.Quantity
                    : UnitConverter.Convert(request.Quantity, request.Unit, ingredient.Unit)
                        ?? throw new InvalidOperationException(
                            $"La unidad {request.Unit} no es compatible con la unidad de {ingredient.Name} ({ingredient.Unit}).");
            }
            catch (OverflowException)
            {
                throw new InvalidOperationException("La cantidad supera el límite permitido.");
            }
            if (quantity == 0m)
                throw new InvalidOperationException("La cantidad del movimiento de stock no puede ser cero.");
            var increases = request.Type is StockMovementType.InvoiceReceipt or StockMovementType.SaleCancellationReturn
                or StockMovementType.RefundReturn or StockMovementType.InitialStock or StockMovementType.Production;
            var decreases = request.Type is StockMovementType.SaleConsumption or StockMovementType.Waste
                or StockMovementType.InvoiceReversal or StockMovementType.ProductionConsumption;
            if ((increases && quantity < 0m) || (decreases && quantity > 0m))
                throw new InvalidOperationException("El signo de la cantidad no corresponde al tipo de movimiento.");

            var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
            if (reason == null)
            {
                var missing = request.Type switch
                {
                    StockMovementType.Adjustment => "Debe indicar el motivo del ajuste de stock.",
                    StockMovementType.Waste => "Debe indicar el motivo de la merma.",
                    StockMovementType.CountAdjustment => "Debe indicar el motivo de la diferencia de conteo.",
                    StockMovementType.InvoiceReversal => "Debe indicar el motivo de la anulación de la factura.",
                    _ => null
                };
                if (missing != null) throw new InvalidOperationException(missing);
            }
            if (request.Type == StockMovementType.Waste
                ? !request.WasteCategory.HasValue || !Enum.IsDefined(typeof(WasteCategory), request.WasteCategory.Value)
                : request.WasteCategory.HasValue)
                throw new InvalidOperationException("Debe indicar una categoría de merma válida.");

            var previous = running.TryGetValue(ingredient.Id, out var current) ? current.Stock : ingredient.CurrentStock;
            decimal resulting;
            try { resulting = checked(previous + quantity); }
            catch (OverflowException)
            {
                throw new InvalidOperationException($"El stock resultante de {ingredient.Name} supera el límite permitido.");
            }
            if (quantity < 0m && resulting < 0m && request.Type != StockMovementType.InvoiceReversal && !request.AllowNegativeStock)
                throw new InvalidOperationException($"Stock insuficiente de {ingredient.Name}. Disponible: {previous} {ingredient.Unit}");

            running[ingredient.Id] = (ingredient, resulting);
            batch.Movements.Add(new StockMovement
            {
                IngredientId = ingredient.Id, Date = date, Type = request.Type, Quantity = quantity,
                Unit = ingredient.Unit, PreviousStock = previous, ResultingStock = resulting,
                Reason = reason, WasteCategory = request.WasteCategory,
                UserId = actor?.Id, Username = actor?.Username,
                SaleId = request.SaleId, RefundId = request.RefundId, InvoiceId = request.InvoiceId,
                StockCountId = request.StockCountId, OrderLineId = request.OrderLineId, ProductionOrderId = request.ProductionOrderId
            });
        }

        batch.Finals.AddRange(running.Values.Select(v => (v.Ingredient, v.Stock)));
        return batch;
    }

    // Cannot fail after Prepare: capacity was reserved and every balance is already computed. The caller saves.
    internal void Commit(StockMovementBatch batch)
    {
        foreach (var (ingredient, stock) in batch.Finals)
            ingredient.CurrentStock = stock;
        foreach (var movement in batch.Movements)
        {
            movement.Id = _storage.GetNextStockMovementId();
            _storage.StockMovements.Add(movement);
        }
    }
}
