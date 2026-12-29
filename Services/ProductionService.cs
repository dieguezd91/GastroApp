using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>
/// What is prepared before it is sold: medialunas, sauces, doughs. A recipe with stock of its own has an ingredient
/// that counts its portions. Selling it, or another recipe that uses it, takes those portions instead of its ingredients.
/// </summary>
public class ProductionService
{
    public const string Unit = "unidad";
    public const decimal MaxQuantity = 100_000m;
    public const int MaxDaysAhead = 30;

    private readonly ITenantStorageAccessor _storageAccessor;
    private readonly SaleService _sales;
    private readonly IngredientService _ingredients;
    private readonly PostgresOrderStore _orders;

    public ProductionService(ITenantStorageAccessor storageAccessor, SaleService sales, IngredientService ingredients, PostgresOrderStore orders)
    {
        _storageAccessor = storageAccessor;
        _sales = sales;
        _ingredients = ingredients;
        _orders = orders;
    }

    // ---- What is prepared in advance ----

    /// <summary>The recipes with stock of their own, and what the orders taken for another day need up to <paramref name="until"/>.</summary>
    public async Task<IReadOnlyList<StockedRecipe>> GetStockedAsync(DateOnly until, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var storage = _storageAccessor.GetCurrent();
        int businessId;
        using (storage.EnterScope()) businessId = storage.RequireLivePermission(actor, Permission.OperateKitchen).BusinessId;
        var scheduled = await _orders.GetScheduledAsync(businessId, branchId, cancellationToken);

        using var workspace = storage.EnterScope();
        var settings = storage.BusinessSettings.Operational ?? new();
        var ordered = _sales.RequirementsOf(scheduled
                .Where(o => DateOnly.FromDateTime(settings.BusinessDayOf(BusinessClock.FromUtc(o.PromisedAtUtc!.Value))) <= until)
                .SelectMany(o => o.Lines).Where(l => l.ActiveQuantity > 0)
                .Select(l => new SaleItem { ProductId = l.ProductId, ProductName = l.ProductName, Quantity = l.ActiveQuantity }))
            .GroupBy(r => r.Ingredient.Id).ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity));
        var planned = storage.ProductionOrders.Where(o => o.IsPending && o.Day <= until)
            .GroupBy(o => o.RecipeId).ToDictionary(g => g.Key, g => g.Sum(o => o.Quantity));
        return storage.Ingredients.Where(i => i.IsActive && i.RecipeId != null)
            .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(i => new StockedRecipe(i.RecipeId!.Value, i, ordered.GetValueOrDefault(i.Id), planned.GetValueOrDefault(i.RecipeId.Value)))
            .ToList();
    }

    /// <summary>Gives a recipe stock of its own, or takes it away when nothing is left of it.</summary>
    public void SetStocked(int recipeId, bool stocked, User? actor)
    {
        _storageAccessor.RequireModuleAccess(AppModule.SalonAndProduction);
        var storage = _storageAccessor.GetCurrent();
        lock (storage.SyncRoot)
        {
            storage.RequireLivePermission(actor, Permission.ManageStock);
            var recipe = RequireRecipe(storage, recipeId);
            var stock = storage.Ingredients.FirstOrDefault(i => i.RecipeId == recipeId);
            if (stocked == (stock?.IsActive == true)) return;
            if (stocked)
            {
                if (stock == null)
                    storage.Ingredients.Add(stock = new Ingredient { Id = storage.GetNextIngredientId(), Unit = Unit, RecipeId = recipeId });
                (stock.Name, stock.IsActive) = (recipe.Name, true);
            }
            else
            {
                if (stock!.CurrentStock != 0m)
                    throw new InvalidOperationException($"Todavía hay stock de {stock.Name}. Ajustalo a cero antes de dejar de elaborarlo con anticipación.");
                if (storage.ProductionOrders.Any(o => o.IsPending && o.RecipeId == recipeId))
                    throw new InvalidOperationException($"{stock.Name} está en la lista para elaborar. Terminalo o quitalo primero.");
                stock.IsActive = false;
            }
            storage.SaveToFile();
        }
    }

    // ---- Preparing it ----

    /// <summary>The orders still to be prepared, then the ones finished or undone since <paramref name="since"/>.</summary>
    public IReadOnlyList<ProductionOrder> GetOrders(DateTime since, User? actor)
    {
        var storage = _storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        storage.RequireLivePermission(actor, Permission.OperateKitchen);
        return storage.ProductionOrders.Where(o => o.IsPending || o.FinishedAt >= since)
            .OrderBy(o => o.IsPending ? 0 : 1).ThenBy(o => o.IsPending ? o.Day.DayNumber : -o.FinishedAt!.Value.Ticks).ThenBy(o => o.Id).ToList();
    }

    /// <summary>The ingredients for that many portions, and which ones are not enough.</summary>
    public IReadOnlyList<ProductionIngredient> GetIngredients(int recipeId, decimal quantity, User? actor)
    {
        var storage = _storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        storage.RequireLivePermission(actor, Permission.OperateKitchen);
        if (quantity is <= 0m or > MaxQuantity || storage.Recipes.FirstOrDefault(r => r.Id == recipeId) is not { } recipe) return [];
        return Needed(recipe, quantity).Select(n => new ProductionIngredient(n.Ingredient.Name, n.Ingredient.Unit, n.Quantity, n.Ingredient.CurrentStock)).ToList();
    }

    public ProductionOrder Plan(int recipeId, decimal quantity, DateOnly day, string? notes, Guid operationId, User? actor) =>
        Change(actor, Permission.OperateKitchen, (storage, user) =>
        {
            if (Stored(storage, operationId) is { } stored) return stored;
            var today = Today(storage);
            if (day < today || day > today.AddDays(MaxDaysAhead))
                throw new InvalidOperationException($"Elegí un día entre hoy y los próximos {MaxDaysAhead}.");
            return Create(storage, recipeId, quantity, day, notes, operationId, user);
        });

    /// <summary>
    /// Records what was prepared: <paramref name="quantity"/> portions of ingredients leave the stock and
    /// <paramref name="obtained"/> portions enter it. It already happened, so missing stock does not stop it.
    /// </summary>
    public ProductionOrder Finish(int orderId, decimal quantity, decimal obtained, User? actor) =>
        Change(actor, Permission.OperateKitchen, (storage, user) =>
        {
            var order = RequireOrder(storage, orderId);
            if (order is { CancelledAt: null, FinishedAt: not null } && (order.Quantity, order.Obtained) == (quantity, obtained)) return order;
            if (!order.IsPending) throw new InvalidOperationException("Esa elaboración ya no está pendiente.");
            Finish(storage, order, quantity, obtained, user);
            return order;
        });

    /// <summary>Records something that was prepared without being on the list.</summary>
    public ProductionOrder Record(int recipeId, decimal quantity, decimal obtained, Guid operationId, User? actor) =>
        Change(actor, Permission.OperateKitchen, (storage, user) =>
        {
            if (Stored(storage, operationId) is { } stored) return stored;
            RequireQuantities(quantity, obtained);
            var order = Create(storage, recipeId, quantity, Today(storage), null, operationId, user);
            Finish(storage, order, quantity, obtained, user);
            return order;
        });

    /// <summary>
    /// Takes it off the list. If it was finished, the ingredients return to the stock and the prepared portions leave it,
    /// which needs them not to have been used.
    /// </summary>
    public ProductionOrder Cancel(int orderId, User? actor)
    {
        var storage = _storageAccessor.GetCurrent();
        bool finished;
        using (storage.EnterScope()) finished = storage.ProductionOrders.Any(o => o.Id == orderId && o.FinishedAt != null);
        return Change(actor, finished ? Permission.ManageStock : Permission.OperateKitchen, (_, user) =>
        {
            var order = RequireOrder(storage, orderId);
            if (order.CancelledAt != null) return order;
            if (order.FinishedAt != null)
            {
                // It was finished meanwhile, and undoing that needs another permission.
                storage.RequireLivePermission(actor, Permission.ManageStock);
                Undo(storage, order, user);
            }
            order.CancelledAt = BusinessClock.Now;
            return order;
        });
    }

    private void Undo(DataStorageService storage, ProductionOrder order, User user)
    {
        var stock = storage.Ingredients.FirstOrDefault(i => i.Id == order.IngredientId);
        if (stock == null || stock.CurrentStock < order.Obtained)
            throw new InvalidOperationException($"No se puede anular: ya se usó parte de lo elaborado de {order.Name}. Corregilo con un ajuste de stock.");
        // An ingredient deleted since then has no stock to give back.
        var movements = storage.StockMovements.Where(m => m.ProductionOrderId == order.Id && storage.Ingredients.Any(i => i.Id == m.IngredientId))
            .Select(m => new StockMovementRequest
            {
                IngredientId = m.IngredientId, Type = StockMovementType.ProductionReversal, Quantity = -m.Quantity,
                Reason = $"Elaboración anulada: {order.Name}", ProductionOrderId = order.Id, AllowNegativeStock = true
            }).ToList();
        _ingredients.Commit(_ingredients.Prepare(movements, user, BusinessClock.Now));
    }

    private void Finish(DataStorageService storage, ProductionOrder order, decimal quantity, decimal obtained, User user)
    {
        RequireQuantities(quantity, obtained);
        var recipe = RequireRecipe(storage, order.RecipeId);
        var stock = RequireStock(storage, order.RecipeId);
        var now = BusinessClock.Now;
        var label = $"Elaboración: {order.Name}";
        var movements = Needed(recipe, quantity).Where(n => n.Quantity > 0m).Select(n => new StockMovementRequest
        {
            IngredientId = n.Ingredient.Id, Type = StockMovementType.ProductionConsumption, Quantity = -n.Quantity,
            Reason = label, ProductionOrderId = order.Id, AllowNegativeStock = true
        }).ToList();
        if (obtained > 0m)
            movements.Add(new StockMovementRequest
            {
                IngredientId = stock.Id, Type = StockMovementType.Production, Quantity = obtained, Reason = label, ProductionOrderId = order.Id
            });
        _ingredients.Commit(_ingredients.Prepare(movements, user, now));
        (order.IngredientId, order.Quantity, order.Obtained, order.FinishedAt, order.FinishedBy) = (stock.Id, quantity, obtained, now, user.Username);
        order.Cost = recipe.HasUnknownCost ? null : Math.Round(recipe.UnitCost * quantity, 4);
    }

    private static ProductionOrder Create(DataStorageService storage, int recipeId, decimal quantity, DateOnly day, string? notes, Guid operationId, User user)
    {
        RequireQuantities(quantity, 0m);
        var recipe = RequireRecipe(storage, recipeId);
        var stock = RequireStock(storage, recipeId);
        var text = notes?.Trim();
        if (text?.Length > ProductionOrder.MaxNotesLength)
            throw new InvalidOperationException($"La aclaración admite hasta {ProductionOrder.MaxNotesLength} caracteres.");
        var order = new ProductionOrder
        {
            Id = storage.GetNextProductionOrderId(), ClientOperationId = operationId, RecipeId = recipeId, Name = recipe.Name, IngredientId = stock.Id,
            Day = day, Quantity = quantity, Notes = string.IsNullOrEmpty(text) ? null : text,
            CreatedAt = BusinessClock.Now, UserId = user.Id, Username = user.Username
        };
        storage.ProductionOrders.Add(order);
        return order;
    }

    // Saving also when nothing changed: the previous attempt may have failed while doing it.
    private ProductionOrder Change(User? actor, Permission permission, Func<DataStorageService, User, ProductionOrder> change)
    {
        _storageAccessor.RequireModuleAccess(AppModule.SalonAndProduction);
        var storage = _storageAccessor.GetCurrent();
        lock (storage.SyncRoot)
        {
            var order = change(storage, storage.RequireLivePermission(actor, permission));
            storage.SaveToFile();
            return order;
        }
    }

    private List<(Ingredient Ingredient, decimal Quantity)> Needed(Recipe recipe, decimal quantity) => _sales.RequirementsToPrepare(recipe, quantity)
        .GroupBy(r => r.Ingredient.Id).Select(g => (g.First().Ingredient, g.Sum(r => r.Quantity))).ToList();

    private static ProductionOrder? Stored(DataStorageService storage, Guid operationId) =>
        storage.ProductionOrders.FirstOrDefault(o => o.ClientOperationId == operationId);

    private static ProductionOrder RequireOrder(DataStorageService storage, int id) =>
        storage.ProductionOrders.FirstOrDefault(o => o.Id == id) ?? throw new InvalidOperationException("Esa elaboración ya no existe.");

    private static Recipe RequireRecipe(DataStorageService storage, int id) =>
        storage.Recipes.FirstOrDefault(r => r.Id == id) ?? throw new InvalidOperationException("La receta ya no existe.");

    private static Ingredient RequireStock(DataStorageService storage, int recipeId) =>
        storage.Ingredients.FirstOrDefault(i => i.RecipeId == recipeId && i.IsActive)
        ?? throw new InvalidOperationException("Esa receta ya no se elabora con anticipación.");

    private static void RequireQuantities(decimal quantity, decimal obtained)
    {
        if (quantity is <= 0m or > MaxQuantity || quantity != Math.Round(quantity, 4))
            throw new InvalidOperationException("Indicá para cuántas porciones se prepara.");
        if (obtained is < 0m or > MaxQuantity || obtained != Math.Round(obtained, 4))
            throw new InvalidOperationException("Indicá cuántas porciones salieron.");
    }

    private static DateOnly Today(DataStorageService storage) =>
        DateOnly.FromDateTime((storage.BusinessSettings.Operational ?? new()).BusinessDayOf(BusinessClock.Now));
}
