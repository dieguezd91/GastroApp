using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Orders of the waiters: validated against the live catalog, stored once, and followed until they are served.</summary>
public class OrderService
{
    public const int MaxLines = 50;
    public const int MaxQuantity = 99;
    private const int RecentOrders = 30;

    private readonly ITenantStorageAccessor _storageAccessor;
    private readonly PostgresOrderStore _store;

    public OrderService(ITenantStorageAccessor storageAccessor, PostgresOrderStore store)
    {
        _storageAccessor = storageAccessor;
        _store = store;
    }

    /// <summary>Active products with their category, in the order the waiter sees them.</summary>
    public IReadOnlyList<(Product Product, string? Category)> GetMenu(User? actor)
    {
        var storage = RequireWaiter(actor, out _);
        using var workspace = storage.EnterScope();
        var categories = storage.ProductCategories.ToDictionary(c => c.Id, c => c.Name);
        return storage.Products.Where(p => p.IsActive)
            .Select(p => (Product: p, Category: p.CategoryId is int id ? categories.GetValueOrDefault(id) : null))
            .OrderBy(p => p.Category == null).ThenBy(p => p.Category, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(p => p.Product.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public Task<IReadOnlyList<Order>> GetRecentAsync(User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        RequireWaiter(actor, out var user);
        return _store.GetRecentAsync(user.BusinessId, branchId, user.Id, RecentOrders, cancellationToken);
    }

    /// <summary>Stores the order, or returns the stored one when the device sends it again.</summary>
    public async Task<Order> SubmitAsync(OrderRequest request, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var storage = RequireWaiter(actor, out var user);
        if (request.ClientOrderId == Guid.Empty)
            throw new OrderRejectedException("El pedido no tiene identificador.");

        var hash = OperationFingerprint.ForOrder(request);
        // Before validating: a stored order stays valid even if the catalog changed between two attempts.
        var stored = await _store.FindAsync(user.BusinessId, request.ClientOrderId, cancellationToken);
        if (stored == null)
        {
            if (request.BranchId != branchId && !await _store.BranchExistsAsync(user.BusinessId, request.BranchId, cancellationToken))
                throw new OrderRejectedException("La sucursal del pedido ya no existe.");
            stored = await _store.AddAsync(Build(storage, request, user, request.BranchId, hash), cancellationToken);
        }
        if (stored.PayloadHash != hash)
            throw new OrderRejectedException("Ya se recibió otro pedido con el mismo identificador.");
        return stored;
    }

    /// <summary>The waiter served it.</summary>
    public async Task<Order> DeliverAsync(int orderId, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        RequireWaiter(actor, out var user);
        await RequireOwnAsync(orderId, user, branchId, cancellationToken);
        if (!await _store.DeliverAsync(user.BusinessId, orderId, cancellationToken))
            throw new OrderRejectedException("El pedido está cancelado.");
        return (await _store.GetAsync(user.BusinessId, orderId, cancellationToken))!;
    }

    /// <summary>Once the kitchen started, only somebody who can cancel sales can cancel the order.</summary>
    public async Task<Order> CancelAsync(int orderId, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        RequireWaiter(actor, out var user);
        var order = await RequireOwnAsync(orderId, user, branchId, cancellationToken);
        var canAlways = RolePermissions.HasPermission(user.Role, Permission.CancelOrRefundSale);
        if (!await _store.CancelAsync(user.BusinessId, orderId, user.Id, canAlways, cancellationToken))
            throw new OrderRejectedException(order.DeliveredAtUtc != null
                ? "El pedido ya se entregó."
                : "Cocina ya empezó a prepararlo. Pedile a un encargado que lo cancele.");
        return (await _store.GetAsync(user.BusinessId, orderId, cancellationToken))!;
    }

    /// <summary>Orders for the kitchen screen and the areas that prepare them.</summary>
    public async Task<(IReadOnlyList<string> Areas, IReadOnlyList<Order> Orders)> GetKitchenAsync(User? actor, int branchId,
        CancellationToken cancellationToken = default)
    {
        var areas = Settings(RequireAccess(actor, Permission.OperateKitchen, out var user)).PreparationAreas;
        var orders = await _store.GetForKitchenAsync(user.BusinessId, branchId, cancellationToken);
        // An area removed from the settings stays visible until its orders are finished.
        var pending = orders.SelectMany(o => o.Lines).Select(l => l.PreparationArea).OfType<string>();
        return (areas.Union(pending, StringComparer.OrdinalIgnoreCase).ToList(), orders);
    }

    public async Task SetPreparationAsync(int orderId, string? area, PreparationStatus status, User? actor, int branchId,
        CancellationToken cancellationToken = default)
    {
        RequireAccess(actor, Permission.OperateKitchen, out var user);
        if (!Enum.IsDefined(status) || string.IsNullOrEmpty(area)
            || !await _store.SetPreparationAsync(user.BusinessId, branchId, orderId, area, status, cancellationToken))
            throw new OrderRejectedException("El pedido cambió: ya se entregó o se canceló.");
    }

    private async Task<Order> RequireOwnAsync(int orderId, User user, int branchId, CancellationToken cancellationToken)
    {
        var order = await _store.GetAsync(user.BusinessId, orderId, cancellationToken);
        var allowed = order?.BranchId == branchId && (order.TakenByUserId == user.Id || order.SentByUserId == user.Id
            || RolePermissions.HasPermission(user.Role, Permission.CancelOrRefundSale));
        return allowed ? order! : throw new OrderRejectedException("No encontramos ese pedido entre los tuyos.");
    }

    private DataStorageService RequireWaiter(User? actor, out User user) => RequireAccess(actor, Permission.TakeTableOrders, out user);

    private DataStorageService RequireAccess(User? actor, Permission permission, out User user)
    {
        _storageAccessor.RequireModuleAccess(AppModule.SalonAndProduction);
        var storage = _storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        user = storage.RequireLivePermission(actor, permission);
        return storage;
    }

    private static BusinessOperationalSettings Settings(DataStorageService storage) => storage.BusinessSettings.Operational ?? new();

    private static Order Build(DataStorageService storage, OrderRequest request, User sender, int branchId, string hash)
    {
        var reference = request.Reference?.Trim() ?? string.Empty;
        if (reference.Length == 0) throw new OrderRejectedException("Indicá la mesa o una referencia.");
        if (reference.Length > Order.MaxReferenceLength)
            throw new OrderRejectedException($"La referencia admite hasta {Order.MaxReferenceLength} caracteres.");
        if (request.Lines is not { Count: > 0 } lines) throw new OrderRejectedException("El pedido no tiene productos.");
        if (lines.Count > MaxLines) throw new OrderRejectedException($"El pedido admite hasta {MaxLines} renglones.");

        using var workspace = storage.EnterScope();
        // The device says who took it, so it only counts when that person can take orders.
        var author = storage.Users.FirstOrDefault(u => u.Id == request.TakenByUserId && u.IsActive
            && RolePermissions.HasPermission(u.Role, Permission.TakeTableOrders)) ?? sender;
        var review = new List<string>();
        var now = DateTime.UtcNow;
        var order = new Order
        {
            BusinessId = sender.BusinessId,
            BranchId = branchId,
            ClientOrderId = request.ClientOrderId,
            PayloadHash = hash,
            BusinessDay = DateOnly.FromDateTime(Settings(storage).BusinessDayOf(BusinessClock.FromUtc(now))),
            Reference = reference,
            Notes = CleanNotes(request.Notes),
            TakenByUserId = author.Id,
            TakenByUsername = author.Username,
            SentByUserId = sender.Id,
            TakenAtUtc = now.AddSeconds(-Math.Max(0, request.AgeSeconds)),
            ReceivedAtUtc = now,
            KitchenAlreadyTold = request.KitchenAlreadyTold,
            Lines = lines.Select((line, index) => BuildLine(storage, line, index, request.KitchenAlreadyTold, review)).ToList()
        };
        order.Total = order.Lines.Sum(l => l.UnitPrice * l.Quantity);
        order.ReviewReason = review.Count == 0 ? null : string.Join(" ", review.Distinct());
        return order;
    }

    // An order already served during an outage is accepted with a warning: refusing it would leave it out of the bill.
    private static OrderLine BuildLine(DataStorageService storage, OrderLineRequest line, int index, bool alreadyServed, List<string> review)
    {
        if (line.Quantity is < 1 or > MaxQuantity)
            throw new OrderRejectedException($"La cantidad de cada producto va de 1 a {MaxQuantity}.");
        var product = storage.Products.FirstOrDefault(p => p.Id == line.ProductId)
            ?? throw new OrderRejectedException("Un producto del pedido ya no existe en el catálogo.");
        if (!product.IsActive)
        {
            if (!alreadyServed) throw new OrderRejectedException($"«{product.Name}» ya no está disponible.");
            review.Add($"«{product.Name}» no estaba disponible al recibir el pedido.");
        }

        var options = line.Options ?? [];
        decimal price;
        string? summary;
        try
        {
            (price, summary) = ProductOptionRules.ValidateAndPriceSelection(product, Select(product, options));
        }
        catch (InvalidOperationException ex)
        {
            if (!alreadyServed) throw new OrderRejectedException($"«{product.Name}»: {ex.Message}");
            review.Add($"Las opciones de «{product.Name}» cambiaron: revisá el precio.");
            price = product.Price;
            summary = string.Join(" · ", options.Select(o => $"{o.Group}: {o.Option}"));
        }

        return new OrderLine
        {
            PreparationArea = Settings(storage).AreaFor(storage.ProductCategories.FirstOrDefault(c => c.Id == product.CategoryId)),
            LineIndex = index,
            ProductId = product.Id,
            ProductName = product.Name,
            UnitPrice = price,
            Quantity = line.Quantity,
            OptionsSummary = string.IsNullOrEmpty(summary) ? null : summary,
            Notes = CleanNotes(line.Notes)
        };
    }

    private static List<(ProductOptionGroup, IReadOnlyList<ProductOptionItem>)> Select(Product product, IReadOnlyList<OrderOptionRequest> options) =>
        options.GroupBy(o => o.Group).Select(chosen =>
        {
            var group = product.OptionGroups.FirstOrDefault(g => g.Name == chosen.Key);
            var items = chosen.Select(o => group?.Options.FirstOrDefault(i => i.IsActive && i.Name == o.Option)
                ?? throw new InvalidOperationException($"La opción «{o.Option}» ya no está disponible.")).ToList();
            return (group!, (IReadOnlyList<ProductOptionItem>)items);
        }).ToList();

    private static string? CleanNotes(string? notes)
    {
        var text = notes?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        return text.Length <= Order.MaxNotesLength
            ? text
            : throw new OrderRejectedException($"Las aclaraciones admiten hasta {Order.MaxNotesLength} caracteres.");
    }
}
