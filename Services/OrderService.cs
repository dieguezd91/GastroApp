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
    private readonly AccountService _accounts;
    private readonly SaleService _sales;

    public OrderService(ITenantStorageAccessor storageAccessor, PostgresOrderStore store, AccountService accounts, SaleService sales)
    {
        _storageAccessor = storageAccessor;
        _store = store;
        _accounts = accounts;
        _sales = sales;
    }

    /// <summary>Active products with their category, in the order the waiter sees them.</summary>
    public IReadOnlyList<(Product Product, string? Category)> GetMenu(User? actor)
    {
        var storage = RequireWaiter(actor, out _);
        using var workspace = storage.EnterScope();
        var categories = storage.ProductCategories.ToDictionary(c => c.Id, c => c.Name);
        return storage.Products.Where(p => p.IsActive && p.IsSoldIn(takeaway: false))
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

        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            return await SubmitInGateAsync(storage, request, user, branchId, cancellationToken);
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    private async Task<Order> SubmitInGateAsync(DataStorageService storage, OrderRequest request, User user, int branchId,
        CancellationToken cancellationToken)
    {
        var hash = OperationFingerprint.ForOrder(request);
        // Before validating: a stored order stays valid even if the catalog changed between two attempts.
        var stored = await _store.FindAsync(user.BusinessId, request.ClientOrderId, cancellationToken);
        if (stored == null)
        {
            if (request.BranchId != branchId && !await _store.BranchExistsAsync(user.BusinessId, request.BranchId, cancellationToken))
                throw new OrderRejectedException("La sucursal del pedido ya no existe.");
            var order = Build(storage, request, user, request.BranchId, hash);
            if (!order.KitchenAlreadyTold && request.BranchId == branchId) RequireStock(order);
            if (await _accounts.FindForOrderAsync(request, order, cancellationToken) is { } account)
            {
                order.AccountId = account.Id;
                // The account may have moved to another table since the waiter saw it.
                order.Reference = account.Name;
            }
            stored = await _store.AddAsync(order, cancellationToken);
            await _accounts.SettleStockInGateAsync(user.BusinessId, branchId, cancellationToken);
        }
        if (stored.PayloadHash != hash)
            throw new OrderRejectedException("Ya se recibió otro pedido con el mismo identificador.");
        return stored;
    }

    /// <summary>
    /// Stores an order to pick up or deliver with its own account, or returns the stored one when it is confirmed again.
    /// <paramref name="prepare"/> completes both, and only runs for a new order.
    /// </summary>
    internal async Task<Order> SubmitTakeawayAsync(OrderRequest request, string hash, User? actor, int branchId,
        Func<Order, TableAccount, Task> prepare, CancellationToken cancellationToken)
    {
        var storage = RequireAccess(actor, Permission.SellPos, out var user);
        if (request.ClientOrderId == Guid.Empty) throw new OrderRejectedException("El pedido no tiene identificador.");
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            var stored = await _store.FindAsync(user.BusinessId, request.ClientOrderId, cancellationToken);
            if (stored == null)
            {
                var order = Build(storage, request, user, branchId, hash, takeaway: true);
                var account = new TableAccount
                {
                    BusinessId = user.BusinessId, BranchId = branchId, Name = order.Reference,
                    // Two customers can have the same name.
                    NameKey = request.ClientOrderId.ToString("N"),
                    WaiterUserId = user.Id, WaiterUsername = user.Username, OpenedAtUtc = order.ReceivedAtUtc
                };
                await prepare(order, account);
                if (!order.IsScheduled) RequireStock(order);
                order.Channel = account.Channel;
                stored = await _store.AddAsync(order, cancellationToken, account);
                await _accounts.SettleStockInGateAsync(user.BusinessId, branchId, cancellationToken);
            }
            return stored.PayloadHash == hash
                ? stored
                : throw new OrderRejectedException($"El primer intento ya se registró como pedido {stored.Number}. Buscalo en la lista antes de cargarlo otra vez.");
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    /// <summary>
    /// Adds products to an order to pick up or deliver that was already sent, as another order of its account: the kitchen
    /// gets only what was added. Confirming it again returns the stored one.
    /// </summary>
    /// <param name="paysWith">Bill the courier has to bring change for, now that it costs more.</param>
    internal async Task<Order> AddToTakeawayAsync(int accountId, OrderRequest request, string hash, decimal? paysWith, User? actor, int branchId,
        CancellationToken cancellationToken)
    {
        var storage = RequireAccess(actor, Permission.SellPos, out var user);
        if (request.ClientOrderId == Guid.Empty) throw new OrderRejectedException("El pedido no tiene identificador.");
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            var stored = await _store.FindAsync(user.BusinessId, request.ClientOrderId, cancellationToken);
            if (stored == null)
            {
                var view = await _accounts.RequireOpenTakeawayAsync(accountId, user, branchId, cancellationToken);
                var account = view.Account;
                if (view.Main is not { CancelledAtUtc: null } main) throw new OrderRejectedException("El pedido está cancelado.");
                if (account.DispatchedAtUtc != null)
                    throw new OrderRejectedException($"El pedido ya salió con {account.Courier}. Cargá lo que falta como un pedido nuevo.");

                var order = Build(storage, request with { Reference = account.Name }, user, branchId, hash, takeaway: true);
                (order.AccountId, order.Channel, order.PromisedAtUtc) = (account.Id, account.Channel, main.PromisedAtUtc);
                // The kitchen gets it together with the rest.
                if (main.IsScheduled) (order.ReleaseAtUtc, order.BusinessDay) = (main.ReleaseAtUtc, main.BusinessDay);
                else RequireStock(order);
                if (account.ExpectedPayment == PaymentMethod.Cash)
                {
                    if (paysWith < view.DueWith(order.Lines))
                        throw new OrderRejectedException("Lo que paga el cliente no alcanza con lo agregado. Preguntale con cuánto va a pagar.");
                    account.PaysWith = paysWith;
                }
                stored = await _store.AddAsync(order, cancellationToken, account);
                await _accounts.SettleStockInGateAsync(user.BusinessId, branchId, cancellationToken);
            }
            return stored.PayloadHash == hash
                ? stored
                : throw new OrderRejectedException($"El primer intento ya se registró como pedido {stored.Number}. Revisá el pedido antes de agregarlo otra vez.");
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    /// <summary>Cancels an order to pick up or deliver with everything that was added to it, or nothing of it.</summary>
    public async Task CancelTakeawayAsync(int accountId, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var storage = RequireAccess(actor, Permission.SellPos, out var user);
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            var view = await _accounts.RequireOpenTakeawayAsync(accountId, user, branchId, cancellationToken);
            if (view.Lines.Any(l => view.Unpaid(l) < l.ActiveQuantity))
                throw new OrderRejectedException("El pedido ya se cobró, entero o en parte: anulá primero esa venta.");
            var canAlways = RolePermissions.HasPermission(user.Role, Permission.CancelOrRefundSale);
            if (!await _store.CancelAsync(user.BusinessId, view.ActiveOrders.Select(o => o.Id).ToList(), user.Id, canAlways, cancellationToken))
                throw new OrderRejectedException("Cocina ya empezó a prepararlo. Pedile a un encargado que lo cancele.");
            await _accounts.SettleStockInGateAsync(user.BusinessId, branchId, cancellationToken);
        }
        finally
        {
            storage.AccountsGate.Release();
        }
    }

    /// <summary>
    /// Sends a charged sale to the kitchen, or returns its order if it was already sent. Null when the business does not
    /// use the kitchen or nothing in the sale needs preparation.
    /// </summary>
    public async Task<Order?> SendSaleAsync(int saleId, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        DataStorageService storage;
        User user;
        try
        {
            storage = RequireAccess(actor, Permission.SellPos, out user);
        }
        catch (PlanAccessDeniedException)
        {
            return null;
        }

        // What was written down on paper was already served.
        using (storage.EnterScope())
            if (storage.Sales.Any(s => s.Id == saleId && s.RecordedOffline)) return null;
        if (BuildFromSale(storage, saleId, user, branchId) is not { } order) return null;
        return await _store.FindAsync(user.BusinessId, order.ClientOrderId, cancellationToken)
            ?? await _store.AddAsync(order, cancellationToken);
    }

    /// <summary>Every order of the branch that was not served yet.</summary>
    public async Task<IReadOnlyList<Order>> GetActiveAsync(User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var storage = RequireBoard(actor, out var user);
        await _accounts.SettleStockAsync(storage, user.BusinessId, branchId, cancellationToken);
        return await DropCancelledSalesAsync(storage, await _store.GetActiveAsync(user.BusinessId, branchId, cancellationToken), cancellationToken);
    }

    /// <summary>It was served or handed over.</summary>
    public async Task<Order> DeliverAsync(int orderId, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        RequireBoard(actor, out var user);
        var order = await RequireOwnAsync(orderId, user, branchId, cancellationToken);
        if (order.Channel is SalesChannel.Pickup or SalesChannel.Delivery)
            throw new OrderRejectedException("Los pedidos para retirar o enviar se entregan desde «Retiro y envíos».");
        if (!await _store.DeliverAsync(user.BusinessId, orderId, cancellationToken))
            throw new OrderRejectedException("El pedido está cancelado.");
        return (await _store.GetAsync(user.BusinessId, orderId, cancellationToken))!;
    }

    /// <summary>Once the kitchen started, only somebody who can cancel sales can cancel the order.</summary>
    public async Task<Order> CancelAsync(int orderId, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var storage = RequireBoard(actor, out var user);
        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            var order = await RequireOwnAsync(orderId, user, branchId, cancellationToken);
            if (order.SaleId is int saleId)
                throw new OrderRejectedException($"El pedido ya está cobrado: anulá la venta #{saleId} y se cancela solo.");
            if (_accounts.PaidUnitsOf(order).Values.Any(units => units > 0))
                throw new OrderRejectedException("El pedido ya se cobró, entero o en parte: anulá primero esa venta.");
            // The delivery fee is in the first one, and what was added would be left alone.
            if (order is { AccountId: int accountId, Channel: SalesChannel.Pickup or SalesChannel.Delivery, CancelledAtUtc: null }
                && (await _store.GetByAccountAsync(accountId, cancellationToken)).Any(o => o.Id > orderId && o.CancelledAtUtc == null))
                throw new OrderRejectedException("A ese pedido se le agregaron productos: cancelalo entero desde «Retiro y envíos».");
            var canAlways = RolePermissions.HasPermission(user.Role, Permission.CancelOrRefundSale);
            if (!await _store.CancelAsync(user.BusinessId, [orderId], user.Id, canAlways, cancellationToken))
                throw new OrderRejectedException(order.DeliveredAtUtc != null
                    ? "El pedido ya se entregó."
                    : "Cocina ya empezó a prepararlo. Pedile a un encargado que lo cancele.");
            await _accounts.SettleStockInGateAsync(user.BusinessId, branchId, cancellationToken);
        }
        finally
        {
            storage.AccountsGate.Release();
        }
        return (await _store.GetAsync(user.BusinessId, orderId, cancellationToken))!;
    }

    /// <summary>
    /// Takes units out of an order that was already sent. The waiter who took it can do it until the kitchen starts;
    /// afterwards it needs somebody who can cancel sales, and what was prepared is recorded as waste.
    /// </summary>
    public async Task<Order> RemoveUnitsAsync(int orderId, int lineId, int quantity, string? reason, User? actor, User? supervisor, int branchId,
        CancellationToken cancellationToken = default)
    {
        var storage = RequireBoard(actor, out var user);
        var motive = CleanNotes(reason) ?? throw new OrderRejectedException("Indicá el motivo.");
        var authority = user;
        if (supervisor != null)
        {
            using var workspace = storage.EnterScope();
            authority = storage.RequireLivePermission(supervisor, Permission.CancelOrRefundSale);
        }
        var canAlways = RolePermissions.HasPermission(authority.Role, Permission.CancelOrRefundSale);

        await storage.AccountsGate.WaitAsync(cancellationToken);
        try
        {
            var order = await RequireOwnAsync(orderId, canAlways ? authority : user, branchId, cancellationToken);
            if (order.SaleId is int saleId)
                throw new OrderRejectedException($"El pedido ya está cobrado: devolvé el producto desde la venta #{saleId}.");
            var line = order.Lines.FirstOrDefault(l => l.Id == lineId);
            var free = line == null || order.CancelledAtUtc != null ? 0 : line.ActiveQuantity - _accounts.PaidUnitsOf(order).GetValueOrDefault(lineId);
            if (quantity < 1 || quantity > free)
                throw new OrderRejectedException(free <= 0
                    ? "Ese producto ya se cobró o se quitó del pedido."
                    : $"Se pueden quitar hasta {free} de «{line!.ProductName}».");
            if (!await _store.RemoveUnitsAsync(user.BusinessId, orderId, lineId, quantity, motive, authority.Id, canAlways, cancellationToken))
                throw new OrderRejectedException("Cocina ya empezó a prepararlo, o ya se entregó. Pedile a un encargado que lo quite.");
            await _accounts.SettleStockInGateAsync(user.BusinessId, branchId, cancellationToken);
        }
        finally
        {
            storage.AccountsGate.Release();
        }
        return (await _store.GetAsync(user.BusinessId, orderId, cancellationToken))!;
    }

    public int PaperWidthMillimeters => (int)Settings(_storageAccessor.GetCurrent()).PaperWidth;

    /// <summary>Orders for the kitchen screen and the areas that prepare them.</summary>
    public async Task<(IReadOnlyList<string> Areas, IReadOnlyList<Order> Orders)> GetKitchenAsync(User? actor, int branchId,
        CancellationToken cancellationToken = default)
    {
        var storage = RequireAccess(actor, Permission.OperateKitchen, out var user);
        await _accounts.SettleStockAsync(storage, user.BusinessId, branchId, cancellationToken);
        var areas = Settings(storage).PreparationAreas;
        var orders = await _store.GetForKitchenAsync(user.BusinessId, branchId, cancellationToken);
        if ((await DropCancelledSalesAsync(storage, orders, cancellationToken)).Count != orders.Count)
            orders = await _store.GetForKitchenAsync(user.BusinessId, branchId, cancellationToken);
        // An area removed from the settings stays visible until its orders are finished.
        var pending = orders.SelectMany(o => o.Lines).Select(l => l.PreparationArea).OfType<string>();
        return (areas.Union(pending, StringComparer.OrdinalIgnoreCase).ToList(), orders);
    }

    /// <param name="removed">Units removed from the ticket that the screen was showing: more may have been removed since.</param>
    public async Task SetPreparationAsync(int orderId, string? area, PreparationStatus status, User? actor, int branchId, int removed = 0,
        CancellationToken cancellationToken = default)
    {
        RequireAccess(actor, Permission.OperateKitchen, out var user);
        if (status == PreparationStatus.CancellationSeen
            && await _store.GetAsync(user.BusinessId, orderId, cancellationToken) is { CancelledAtUtc: null } order
            && order.Lines.Where(l => l.PreparationArea == area).Sum(l => l.RemovedQuantity) != removed)
            throw new OrderRejectedException("El pedido cambió de nuevo: miralo antes de confirmar.");
        if (!Enum.IsDefined(status) || string.IsNullOrEmpty(area)
            || !await _store.SetPreparationAsync(user.BusinessId, branchId, orderId, area, status, cancellationToken))
            throw new OrderRejectedException("El pedido cambió: ya se entregó o se canceló.");
    }

    // Same rule as the point of sale. An order that was already served is accepted anyway, and the stock shows the difference.
    private void RequireStock(Order order)
    {
        // The delivery fee is not a product.
        var (isValid, message) = _sales.ValidateStock(order.Lines.Where(l => l.ProductId != 0)
            .Select(l => new SaleItem { ProductId = l.ProductId, ProductName = l.ProductName, Quantity = l.Quantity }).ToList());
        if (!isValid) throw new OrderRejectedException(message);
    }

    private async Task<Order> RequireOwnAsync(int orderId, User user, int branchId, CancellationToken cancellationToken)
    {
        var order = await _store.GetAsync(user.BusinessId, orderId, cancellationToken);
        var allowed = order?.BranchId == branchId && (order.TakenByUserId == user.Id || order.SentByUserId == user.Id
            || ((order.SaleId != null || order.Channel != SalesChannel.Salon) && RolePermissions.HasPermission(user.Role, Permission.SellPos))
            || RolePermissions.HasPermission(user.Role, Permission.CancelOrRefundSale));
        return allowed ? order! : throw new OrderRejectedException("No encontramos ese pedido entre los tuyos.");
    }

    // Checked when the orders are read instead of when the sale is cancelled, so the notice to the kitchen cannot be lost.
    private async Task<IReadOnlyList<Order>> DropCancelledSalesAsync(DataStorageService storage, IReadOnlyList<Order> orders,
        CancellationToken cancellationToken)
    {
        var fromSales = orders.Where(o => o.SaleId != null && o.CancelledAtUtc == null).ToList();
        if (fromSales.Count == 0) return orders;

        var cancelled = CancelledSales(storage, fromSales);
        foreach (var (order, userId) in cancelled)
            await _store.CancelAsync(order.BusinessId, [order.Id], userId, evenIfStarted: true, cancellationToken);
        return orders.Except(cancelled.Select(c => c.Order)).ToList();
    }

    private static List<(Order Order, int UserId)> CancelledSales(DataStorageService storage, List<Order> orders)
    {
        using var workspace = storage.EnterScope();
        return orders.Join(storage.Sales.Where(s => s.Status == SaleStatus.Cancelled), o => o.SaleId, s => (int?)s.Id,
            (o, s) => (o, s.CancelledByUserId ?? 0)).ToList();
    }

    private static Order? BuildFromSale(DataStorageService storage, int saleId, User seller, int branchId)
    {
        using var workspace = storage.EnterScope();
        var settings = Settings(storage);
        var sale = storage.Sales.FirstOrDefault(s => s.Id == saleId && s.Status != SaleStatus.Cancelled);
        if (!settings.SendSalesToKitchen || sale?.ClientOperationId is not Guid operationId) return null;

        var categories = storage.Products.ToDictionary(p => p.Id, p => p.CategoryId);
        var lines = sale.Items.Select((item, index) => new OrderLine
        {
            LineIndex = index,
            ProductId = item.ProductId,
            ProductName = item.ProductName,
            UnitPrice = item.Price,
            Quantity = item.Quantity,
            OptionsSummary = item.SelectedOptionsSummary,
            Notes = item.Notes,
            PreparationArea = settings.AreaFor(storage.ProductCategories.FirstOrDefault(c => c.Id == categories.GetValueOrDefault(item.ProductId)))
        }).ToList();
        if (lines.All(l => l.PreparationArea == null)) return null;

        var now = DateTime.UtcNow;
        return new Order
        {
            BusinessId = seller.BusinessId,
            BranchId = branchId,
            ClientOrderId = operationId,
            PayloadHash = OperationFingerprint.ForSaleCheckout(sale),
            BusinessDay = DateOnly.FromDateTime(settings.BusinessDayOf(BusinessClock.FromUtc(now))),
            Channel = SalesChannel.Counter,
            SaleId = sale.Id,
            Reference = "Mostrador",
            TakenByUserId = seller.Id,
            TakenByUsername = seller.Username,
            SentByUserId = seller.Id,
            TakenAtUtc = now,
            ReceivedAtUtc = now,
            // The sale already discounted it.
            StockSettledAtUtc = now,
            Total = sale.Total,
            Lines = lines
        };
    }

    private DataStorageService RequireBoard(User? actor, out User user) => RequireAccess(actor,
        actor != null && RolePermissions.HasPermission(actor.Role, Permission.SellPos) ? Permission.SellPos : Permission.TakeTableOrders, out user);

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

    private static Order Build(DataStorageService storage, OrderRequest request, User sender, int branchId, string hash, bool takeaway = false)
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
            Lines = lines.Select((line, index) => BuildLine(storage, line, index, takeaway, request.KitchenAlreadyTold, review)).ToList()
        };
        order.Total = order.Lines.Sum(l => l.UnitPrice * l.Quantity);
        order.ReviewReason = review.Count == 0 ? null : string.Join(" ", review.Distinct());
        return order;
    }

    // An order already served during an outage is accepted with a warning: refusing it would leave it out of the bill.
    private static OrderLine BuildLine(DataStorageService storage, OrderLineRequest line, int index, bool takeaway, bool alreadyServed, List<string> review)
    {
        if (line.Quantity is < 1 or > MaxQuantity)
            throw new OrderRejectedException($"La cantidad de cada producto va de 1 a {MaxQuantity}.");
        var product = storage.Products.FirstOrDefault(p => p.Id == line.ProductId)
            ?? throw new OrderRejectedException("Un producto del pedido ya no existe en el catálogo.");
        if (takeaway) product = product.ForTakeaway();
        if (!product.IsActive || !product.IsSoldIn(takeaway))
        {
            if (!alreadyServed && product.IsActive) throw new OrderRejectedException($"«{product.Name}» {(takeaway ? "solo se vende en el local" : "solo se vende para retiro y envío")}.");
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
