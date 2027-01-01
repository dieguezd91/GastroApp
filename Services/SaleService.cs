using GastroApp.Models;
using GastroApp.Shared.Pos;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

public class SaleService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private RecipeService? _recipeService;
    private IngredientService? _ingredientService;
    private readonly CashTerminal _terminal;
    private DataStorageService _storage => _getStorage();

    public SaleService(DataStorageService storage, CashTerminal? terminal = null)
    {
        _terminal = terminal ?? new CashTerminal();
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
    }

    [ActivatorUtilitiesConstructor]
    public SaleService(
        ITenantStorageAccessor storageAccessor,
        RecipeService recipeService,
        IngredientService ingredientService,
        CashTerminal? terminal = null)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _terminal = terminal ?? new CashTerminal();
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
        _recipeService = recipeService;
        _ingredientService = ingredientService;
    }

    // Setters para evitar dependencias circulares
    public void SetRecipeService(RecipeService recipeService)
    {
        _recipeService = recipeService;
    }

    public void SetIngredientService(IngredientService ingredientService)
    {
        _ingredientService = ingredientService;
    }

    public List<Sale> GetAll()
    {
        using var workspace = _storage.EnterScope();
        return _storage.Sales.ToList();
    }

    public List<Sale> GetToday()
    {
        using var workspace = _storage.EnterScope();
        var today = CurrentBusinessDay;
        return _storage.Sales
            .Where(s => BusinessDayOf(s.Date) == today && s.Status == SaleStatus.Completed)
            .ToList();
    }

    // The seller is optional for internal callers; when given it must be a live user.
    public void Add(Sale sale, User? seller = null)
        => Add(sale, seller, supervisorAuthorizer: null);

    public void Add(Sale sale, User? seller, User? supervisorAuthorizer)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        lock (_storage.SyncRoot)
            AddCore(sale, seller, supervisorAuthorizer);
    }

    /// <summary>
    /// Charges lines of an account at the price they were ordered. Their stock was discounted when they were sent, so it
    /// is not touched here. A line is never charged twice: what other sales already charged is checked in the same lock.
    /// </summary>
    internal void AddForAccount(Sale sale, User seller, User? supervisorAuthorizer, IReadOnlyDictionary<int, int> orderedUnits)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        lock (_storage.SyncRoot)
        {
            var existing = _storage.Sales.FirstOrDefault(s => s.ClientOperationId != null && s.ClientOperationId == sale.ClientOperationId);
            var onAccount = _storage.AccountPayments
                .Where(p => p.AccountId == sale.AccountId && p.VoidedAt == null && p.SaleId == existing?.Id).ToList();
            if (existing == null && onAccount.Count > 0) RequireWholeAccount(sale, onAccount, orderedUnits);
            sale.Payments = MergePayments(onAccount, sale.Payments);
            AddCore(sale, seller, supervisorAuthorizer, orderedUnits, onAccount);
        }
    }

    // What was paid on account belongs to everybody at the table, so it cannot be taken by the products of one of them.
    private void RequireWholeAccount(Sale sale, List<AccountPayment> onAccount, IReadOnlyDictionary<int, int> orderedUnits)
    {
        var paid = GetPaidUnits(new HashSet<int> { sale.AccountId ?? 0 });
        var charged = sale.Items.GroupBy(i => i.OrderLineId ?? 0).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        if (orderedUnits.Any(o => paid.GetValueOrDefault(o.Key) + charged.GetValueOrDefault(o.Key) < o.Value))
            throw new InvalidOperationException("La cuenta tiene pagos parciales: hay que cobrar todo lo que falta junto.");
        if (onAccount.Sum(p => p.Amount) > sale.Total)
            throw new InvalidOperationException("Los pagos parciales superan lo que hay que cobrar. Anulá uno antes de cobrar.");
    }

    // A sale has one payment per method.
    private static List<SalePayment> MergePayments(List<AccountPayment> onAccount, List<SalePayment>? payments) => onAccount
        .Select(p => new SalePayment { PaymentMethod = p.PaymentMethod, Amount = p.Amount, ReceivedAmount = p.ReceivedAmount, TipAmount = p.TipAmount })
        .Concat(payments ?? []).GroupBy(p => p.PaymentMethod).Select(g => new SalePayment
        {
            PaymentMethod = g.Key,
            Amount = g.Sum(p => p.Amount),
            ReceivedAmount = g.Any(p => p.ReceivedAmount != null) ? g.Sum(p => p.ReceivedAmount) : null,
            TipAmount = g.Sum(p => p.TipAmount)
        }).ToList();

    /// <summary>Puts money of an account in the register before charging it. Repeating the operation stores it once.</summary>
    internal void AddAccountPayment(int accountId, string accountName, decimal due, Guid operationId, List<SalePayment> payments, User actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        lock (_storage.SyncRoot)
        {
            if (operationId == Guid.Empty) throw new InvalidOperationException("El identificador de operación no puede ser vacío.");
            var stored = _storage.AccountPayments.Where(p => p.ClientOperationId == operationId).ToList();
            if (stored.Count > 0)
            {
                // Stores the first attempt if its save had failed.
                _storage.SaveToFile();
                if (stored.Any(p => p.AccountId != accountId) || !stored.Select(p => (p.PaymentMethod, p.Amount, p.ReceivedAmount, p.TipAmount)).ToHashSet()
                        .SetEquals(payments.Select(p => (p.PaymentMethod, p.Amount, p.ReceivedAmount, p.TipAmount))))
                    throw new InvalidOperationException($"El primer intento ya se registró, por {PosFormat.Money(stored.Sum(p => p.Amount))}. Cerrá esta ventana y revisá la cuenta.");
                return;
            }
            var amount = payments.Sum(p => p.Amount);
            var (isValid, errorMessage) = ValidatePayments(payments, amount);
            if (!isValid || amount <= 0m) throw new InvalidOperationException(isValid ? "Indicá un importe mayor que cero." : errorMessage);
            if (amount >= due) throw new InvalidOperationException("La cuenta cambió: ese importe ya cubre todo lo que falta. Cobrala completa.");
            if (_terminal.RegisterIn(_storage) is not { IsOpen: true } register)
                throw new InvalidOperationException("Debe haber una caja abierta para cobrar.");
            _storage.EnsureCashMovementCapacity();

            var now = BusinessClock.Now;
            foreach (var payment in payments)
            {
                _storage.AccountPayments.Add(new AccountPayment
                {
                    Id = _storage.GetNextAccountPaymentId(), AccountId = accountId, ClientOperationId = operationId,
                    PaymentMethod = payment.PaymentMethod, Amount = payment.Amount, ReceivedAmount = payment.ReceivedAmount,
                    TipAmount = payment.TipAmount, CashRegisterId = register.Id, Date = now, UserId = actor.Id, Username = actor.Username
                });
                if (payment.PaymentMethod == PaymentMethod.Cash)
                    _storage.CashMovements.Add(new CashMovement
                    {
                        Id = _storage.GetNextCashMovementId(), CashRegisterId = register.Id, Date = now, Type = CashMovementType.AccountPayment,
                        Amount = payment.Amount, UserId = actor.Id, Username = actor.Username, Reason = accountName, ClientOperationId = operationId
                    });
            }
            _storage.SaveToFile();
        }
    }

    internal void VoidAccountPayment(int paymentId, User? actor)
    {
        lock (_storage.SyncRoot)
        {
            var user = _storage.RequireLivePermission(actor, Permission.CancelOrRefundSale);
            if (_storage.AccountPayments.FirstOrDefault(p => p.Id == paymentId) is not { IsPending: true } payment)
                throw new InvalidOperationException("El pago ya se anuló o ya forma parte de una venta.");
            var now = BusinessClock.Now;
            if (payment.PaymentMethod == PaymentMethod.Cash)
            {
                var register = RequireDrawerCash(payment.Amount, "Debe haber una caja abierta para devolver un pago en efectivo.");
                _storage.CashMovements.Add(new CashMovement
                {
                    Id = _storage.GetNextCashMovementId(), CashRegisterId = register.Id, Date = now, Type = CashMovementType.AccountPaymentVoid,
                    Amount = payment.Amount, UserId = user.Id, Username = user.Username
                });
            }
            payment.VoidedAt = now;
            _storage.SaveToFile();
        }
    }

    /// <summary>What was charged of the accounts: units of each order line, payments no sale took yet, and fixed discounts already given.</summary>
    internal (IReadOnlyDictionary<int, int> PaidUnits, ILookup<int, AccountPayment> Pending, IReadOnlyDictionary<int, decimal> FixedDiscounts) GetAccountPayments(
        IReadOnlySet<int> accountIds)
    {
        using var workspace = _storage.EnterScope();
        var fixedDiscounts = _storage.Sales
            .Where(s => s.AccountId is int id && accountIds.Contains(id) && s.Status != SaleStatus.Cancelled && s.DiscountType == DiscountType.Fixed)
            .GroupBy(s => s.AccountId!.Value).ToDictionary(g => g.Key, g => g.Sum(s => s.DiscountAmount));
        return (GetPaidUnits(accountIds), _storage.AccountPayments.Where(p => p.IsPending && accountIds.Contains(p.AccountId)).ToLookup(p => p.AccountId), fixedDiscounts);
    }

    /// <summary>The sale of that operation is registered, even if its save failed.</summary>
    internal bool IsRegistered(Guid? operationId)
    {
        using var workspace = _storage.EnterScope();
        return operationId != null && _storage.Sales.Any(s => s.ClientOperationId == operationId);
    }

    /// <summary>Tips of the business day by account. Those of a payment on account belong to the day it was received, not to the day of its sale.</summary>
    internal IReadOnlyDictionary<int, decimal> GetTipsToday()
    {
        using var workspace = _storage.EnterScope();
        var today = CurrentBusinessDay;
        var cancelled = _storage.Sales.Where(s => s.AccountId != null && s.Status == SaleStatus.Cancelled).Select(s => s.Id).ToHashSet();
        var onAccount = _storage.AccountPayments.Where(p => p.TipAmount > 0m && p.VoidedAt == null && !(p.SaleId is int id && cancelled.Contains(id))).ToList();
        var takenBySale = onAccount.Where(p => p.SaleId != null).ToLookup(p => p.SaleId!.Value, p => p.TipAmount);
        return _storage.Sales.Where(s => s.AccountId != null && s.Status != SaleStatus.Cancelled && BusinessDayOf(s.Date) == today)
            .Select(s => (Account: s.AccountId!.Value, Tip: s.Payments.Sum(p => p.TipAmount) - takenBySale[s.Id].Sum()))
            .Concat(onAccount.Where(p => BusinessDayOf(p.Date) == today).Select(p => (Account: p.AccountId, Tip: p.TipAmount)))
            .Where(t => t.Tip > 0m).GroupBy(t => t.Account).ToDictionary(g => g.Key, g => g.Sum(t => t.Tip));
    }

    /// <summary>Units of each order line charged by the sales of the account that were not cancelled.</summary>
    internal IReadOnlyDictionary<int, int> GetPaidUnits(IReadOnlySet<int> accountIds)
    {
        using var workspace = _storage.EnterScope();
        return _storage.Sales.Where(s => s.AccountId is int id && accountIds.Contains(id) && s.Status != SaleStatus.Cancelled)
            .SelectMany(s => s.Items).Where(i => i.OrderLineId != null)
            .GroupBy(i => i.OrderLineId!.Value).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
    }

    private void RequireUnpaid(Sale sale, IReadOnlyDictionary<int, int> orderedUnits)
    {
        var paid = GetPaidUnits(new HashSet<int> { sale.AccountId ?? 0 });
        foreach (var line in (sale.Items ?? []).GroupBy(i => i.OrderLineId))
            if (line.Key is not int id || line.Any(i => i.Quantity <= 0)
                || paid.GetValueOrDefault(id) + line.Sum(i => (long)i.Quantity) > orderedUnits.GetValueOrDefault(id))
                throw new InvalidOperationException("La cuenta cambió: parte ya se cobró o se canceló. Revisala antes de cobrar.");
    }

    private void AddCore(Sale sale, User? seller, User? supervisorAuthorizer, IReadOnlyDictionary<int, int>? orderedUnits = null,
        List<AccountPayment>? onAccount = null)
    {
        if (sale == null)
            throw new InvalidOperationException("La venta debe contener al menos un producto.");
        if (orderedUnits == null && (sale.AccountId != null || sale.Items?.Any(i => i?.OrderLineId != null) == true))
            throw new InvalidOperationException("Las cuentas se cobran desde el salón.");
        if (sale.ClientOperationId == Guid.Empty)
            throw new InvalidOperationException("El identificador de operación no puede ser vacío.");

        var operatorUser = _storage.FindLiveUser(seller);
        if (seller != null && operatorUser == null)
            throw new UnauthorizedAccessException("Se requiere un usuario vigente para registrar la venta.");
        if (operatorUser != null && !RolePermissions.HasPermission(operatorUser.Role, Permission.SellPos))
            throw new UnauthorizedAccessException("Tu rol no tiene permiso para registrar ventas en el punto de venta.");

        // Never trust caller-populated supervisor audit fields.
        sale.DiscountAuthorizedByUserId = null;
        sale.DiscountAuthorizedByUsername = null;

        if (sale.ClientOperationId is Guid opId)
        {
            var existing = _storage.Sales.FirstOrDefault(s => s.ClientOperationId == opId);
            if (existing != null)
            {
                if (!string.Equals(OperationFingerprint.ForSaleCheckout(existing), OperationFingerprint.ForSaleCheckout(sale), StringComparison.Ordinal))
                    throw new InvalidOperationException("El identificador de operación ya fue utilizado para otra operación distinta.");

                // Stores the first attempt if its save had failed; otherwise there is nothing to write.
                _storage.SaveToFile();
                CopyStoredSaleMetadata(existing, sale);
                return;
            }
        }

        var fromAccount = orderedUnits != null;
        if (fromAccount) RequireUnpaid(sale, orderedUnits!);
        var (isValid, errorMessage) = ValidateSale(sale, checkStock: !fromAccount);
        if (!isValid)
            throw new InvalidOperationException(errorMessage);

        if (!fromAccount && sale.Items.Select(i => _storage.Products.FirstOrDefault(p => p?.Id == i.ProductId)).FirstOrDefault(p => p?.IsSoldIn(takeaway: false) == false) is { } other)
            throw new InvalidOperationException($"«{other.Name}» solo se vende para retiro y envío: quitalo del carrito.");

        // The cart can be older than the catalog: a sale is only stored at today's prices.
        var priceChange = fromAccount ? null : sale.Items.Select(PriceChangeOf).FirstOrDefault(c => c != null);
        if (priceChange != null)
            throw new SalePriceChangedException(priceChange);

        var liveSupervisor = RequireDiscountAuthorization(sale, operatorUser, seller, supervisorAuthorizer);

        _storage.EnsureSaleCapacity();
        var registerId = _terminal.RegisterIn(_storage)!.Id;
        // The payments on account already entered the register that received them.
        var cashAmount = sale.Payments.Where(p => p.PaymentMethod == PaymentMethod.Cash).Sum(p => p.Amount)
            - (onAccount?.Where(p => p.PaymentMethod == PaymentMethod.Cash).Sum(p => p.Amount) ?? 0m);
        if (cashAmount > 0m)
        {
            _storage.EnsureCashMovementCapacity();
            try { _ = checked(_storage.GetExpectedCash(registerId) + cashAmount); }
            catch (OverflowException) { throw new InvalidOperationException("El saldo de caja supera el límite permitido."); }
        }

        // Plan and validate the whole deduction (aggregated per ingredient) before anything changes, so a
        // failure leaves no sale, movement, cash movement or counter behind. After this point nothing can fail.
        var executionNow = BusinessClock.Now;
        var saleDate = sale.RecordedOffline && sale.ClientRecordedAt.HasValue
            ? BusinessClock.FromUtc(BusinessClock.ToUtc(sale.ClientRecordedAt.Value))
            : executionNow;
        var (lines, totals) = PlanDeductions(fromAccount ? [] : sale.Items);
        var batch = totals.Count == 0 ? null : RequireIngredientService().Prepare(totals.Select(t =>
            new StockMovementRequest { IngredientId = t.IngredientId, Type = StockMovementType.SaleConsumption, Quantity = -t.Quantity }).ToList(),
            operatorUser, executionNow);

        var recipes = _storage.Recipes.ToDictionary(r => r.Id);
        foreach (var item in sale.Items)
        {
            item.Notes = string.IsNullOrWhiteSpace(item.Notes) ? null : item.Notes.Trim();
            item.SelectedOptionsSummary = string.IsNullOrWhiteSpace(item.SelectedOptionsSummary) ? null : item.SelectedOptionsSummary.Trim();
            // Like the sale snapshot, the per-line one is owned by checkout; legacy lines keep null.
            item.StockConsumption = new();
            // Checkout owns the fiscal rate too: never trust a caller-provided one.
            item.VatRate = _storage.Products.FirstOrDefault(p => p != null && p.Id == item.ProductId)?.VatRate
                ?? FiscalRules.DefaultSalesVatRate;
            // The cost of today, so that a later invoice does not change the margin of this sale. A delivery fee has none.
            item.UnitCost = item.ProductId <= 0 ? 0m : ProductCosts.Of(_storage.Products.FirstOrDefault(p => p?.Id == item.ProductId), recipes) is { } cost ? Math.Round(cost, 4) : null;
        }

        if (!fromAccount) sale.Channel = SalesChannel.Counter;
        // The checkout owns the snapshot; no caller-provided deductions are trusted.
        sale.StockConsumption = new();
        sale.Id = _storage.GetNextSaleId();
        sale.CashRegisterId = registerId;
        sale.CreatedByUserId = operatorUser?.Id;
        sale.CreatedByUsername = operatorUser?.Username;
        sale.DiscountAuthorizedByUserId = liveSupervisor?.Id;
        sale.DiscountAuthorizedByUsername = liveSupervisor?.Username;
        sale.Date = saleDate;
        _storage.Sales.Add(sale);
        foreach (var payment in onAccount ?? [])
        {
            payment.SaleId = sale.Id;
            foreach (var movement in _storage.CashMovements.Where(m => m.Type == CashMovementType.AccountPayment && m.ClientOperationId == payment.ClientOperationId))
                movement.SaleId = sale.Id;
        }

        // Snapshots record the same quantities the ledger deducts: per line, and aggregated for cancellation.
        foreach (var (item, entry) in lines)
        {
            sale.StockConsumption.Add(new SaleStockConsumption { IngredientId = entry.IngredientId, Quantity = entry.Quantity, Unit = entry.Unit });
            // Per-line copy lets a partial refund restock proportionally; the aggregate stays intact.
            item.StockConsumption!.Add(new SaleStockConsumption { IngredientId = entry.IngredientId, Quantity = entry.Quantity, Unit = entry.Unit });
        }
        if (batch != null)
        {
            foreach (var movement in batch.Movements)
                movement.SaleId = sale.Id;
            _ingredientService!.Commit(batch);
        }
        sale.IsStockConsumptionReliable = true;

        if (cashAmount > 0m)
            _storage.CashMovements.Add(new CashMovement
            {
                Id = _storage.GetNextCashMovementId(), CashRegisterId = registerId,
                Date = executionNow, Type = CashMovementType.Sale,
                Amount = cashAmount, SaleId = sale.Id
            });

        // Guardar el estado final incluso si ningún producto tiene receta.
        _storage.SaveToFile();
    }

    private static void CopyStoredSaleMetadata(Sale source, Sale target)
    {
        target.Id = source.Id;
        target.CashRegisterId = source.CashRegisterId;
        target.Date = source.Date;
        target.Channel = source.Channel;
        target.CreatedByUserId = source.CreatedByUserId;
        target.CreatedByUsername = source.CreatedByUsername;
        target.Status = source.Status;
        target.DiscountAuthorizedByUserId = source.DiscountAuthorizedByUserId;
        target.DiscountAuthorizedByUsername = source.DiscountAuthorizedByUsername;
        target.IsStockConsumptionReliable = source.IsStockConsumptionReliable;
        target.StockConsumption = source.StockConsumption?
            .Select(c => new SaleStockConsumption { IngredientId = c.IngredientId, Quantity = c.Quantity, Unit = c.Unit })
            .ToList();

        for (var i = 0; i < target.Items.Count && i < source.Items.Count; i++)
        {
            target.Items[i].Notes = source.Items[i].Notes;
            target.Items[i].SelectedOptionsSummary = source.Items[i].SelectedOptionsSummary;
            target.Items[i].VatRate = source.Items[i].VatRate;
            target.Items[i].UnitCost = source.Items[i].UnitCost;
            target.Items[i].StockConsumption = source.Items[i].StockConsumption?
                .Select(c => new SaleStockConsumption { IngredientId = c.IngredientId, Quantity = c.Quantity, Unit = c.Unit })
                .ToList();
        }
    }

    // Validate the entire restoration before changing any ingredient or audit state.
    public void Cancel(int saleId, string? reason, User? cancellingUser)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        lock (_storage.SyncRoot)
            CancelCore(saleId, reason, cancellingUser);
    }

    private void CancelCore(int saleId, string? reason, User? cancellingUser)
    {
        var sale = _storage.Sales.FirstOrDefault(s => s.Id == saleId)
            ?? throw new InvalidOperationException("La venta no existe.");
        if (sale.Status != SaleStatus.Completed)
            throw new InvalidOperationException("La venta ya no está completada.");
        // Refunds and cancellation are separate operations (S9): a refunded sale is not voided afterwards.
        if (_storage.SaleRefunds.Any(r => r != null && r.SaleId == saleId))
            throw new InvalidOperationException("La venta tiene devoluciones registradas; no puede anularse.");
        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
            throw new InvalidOperationException("Debe indicar un motivo de cancelación.");

        if (cancellingUser == null || !cancellingUser.IsActive
            || !RolePermissions.HasPermission(cancellingUser.Role, Permission.CancelOrRefundSale))
            throw new UnauthorizedAccessException("Se requiere un usuario administrador vigente.");

        var user = _storage.Users.FirstOrDefault(u => u.Id == cancellingUser.Id);
        if (user == null || user.Id <= 0 || !user.IsActive || string.IsNullOrWhiteSpace(user.Username)
            || user.Username != cancellingUser.Username
            || !RolePermissions.HasPermission(user.Role, Permission.CancelOrRefundSale)
            || user.Role != cancellingUser.Role)
            throw new UnauthorizedAccessException("Se requiere un usuario administrador vigente.");

        if (!sale.IsStockConsumptionReliable || sale.StockConsumption == null)
            throw new InvalidOperationException("La venta no tiene un registro confiable de stock consumido.");

        var additions = new Dictionary<int, (Ingredient Ingredient, decimal Quantity)>();
        foreach (var entry in sale.StockConsumption)
        {
            if (entry == null || entry.IngredientId <= 0 || entry.Quantity <= 0m
                || string.IsNullOrWhiteSpace(entry.Unit))
                throw new InvalidOperationException("El registro de stock consumido es inválido.");

            var ingredient = _storage.Ingredients.FirstOrDefault(i => i.Id == entry.IngredientId);
            // A deleted ingredient has no stock to restore: its entry is skipped and records nothing, so the
            // cancellation (which has no alternative route) is never blocked by it. A changed unit still rejects.
            if (ingredient == null) continue;
            if (ingredient.Unit != entry.Unit)
                throw new InvalidOperationException("El ingrediente cambió de unidad.");

            try
            {
                var previous = additions.TryGetValue(entry.IngredientId, out var aggregate)
                    ? aggregate.Quantity : 0m;
                additions[entry.IngredientId] = (ingredient, checked(previous + entry.Quantity));
            }
            catch (OverflowException)
            {
                throw new InvalidOperationException("El stock a restaurar supera el límite permitido.");
            }
        }

        foreach (var addition in additions.Values)
        {
            try
            {
                _ = checked(addition.Ingredient.CurrentStock + addition.Quantity);
            }
            catch (OverflowException)
            {
                throw new InvalidOperationException("El stock a restaurar supera el límite permitido.");
            }
        }

        var cashAmount = GetCashCollected(saleId);
        var register = cashAmount > 0m
            ? RequireDrawerCash(cashAmount, "Debe haber una caja abierta para anular una venta cobrada en efectivo.")
            : null;

        var now = BusinessClock.Now;
        var batch = additions.Count == 0 ? null : RequireIngredientService().Prepare(additions.Values.Select(a =>
            new StockMovementRequest { IngredientId = a.Ingredient.Id, Type = StockMovementType.SaleCancellationReturn,
                Quantity = a.Quantity, Reason = trimmedReason, SaleId = sale.Id }).ToList(), user, now);
        if (batch != null)
            _ingredientService!.Commit(batch);

        sale.Status = SaleStatus.Cancelled;
        sale.CancellationReason = trimmedReason;
        sale.CancelledAt = now;
        sale.CancelledByUserId = user.Id;
        sale.CancelledByUsername = user.Username;
        if (register != null)
            _storage.CashMovements.Add(new CashMovement
            {
                Id = _storage.GetNextCashMovementId(), CashRegisterId = register.Id, Date = now,
                Type = CashMovementType.SaleCancellation, Amount = cashAmount, SaleId = sale.Id,
                UserId = user.Id, Username = user.Username, Reason = trimmedReason
            });
        _storage.SaveToFile();
    }

    // Cash the sale actually put in a drawer; legacy sales without a movement put none.
    public decimal GetCashCollected(int saleId)
    {
        using var workspace = _storage.EnterScope();
        return _storage.CashMovements
        .Where(m => m != null && m.SaleId == saleId && m.Type is CashMovementType.Sale or CashMovementType.AccountPayment).Sum(m => m.Amount);
    }

    // Money leaves the register open now, even when the sale belongs to another session. Rejects before any mutation.
    private CashRegister RequireDrawerCash(decimal amount, string noRegisterMessage)
    {
        var register = _terminal.RegisterIn(_storage);
        if (register?.IsOpen != true)
            throw new InvalidOperationException(noRegisterMessage);
        decimal available;
        try
        {
            available = _storage.GetExpectedCash(register.Id);
            _ = checked(available - amount);
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException("El saldo de caja supera el límite permitido.");
        }
        if (amount > available)
            throw new InvalidOperationException("El monto supera el efectivo disponible en caja.");
        _storage.EnsureCashMovementCapacity();
        return register;
    }

    /// <summary>How old a sale loaded from paper can be.</summary>
    public const int MaxPaperSaleDays = 7;

    public (bool IsValid, string ErrorMessage) ValidateSale(Sale sale) => ValidateSale(sale, checkStock: true);

    private (bool IsValid, string ErrorMessage) ValidateSale(Sale sale, bool checkStock)
    {
        using var workspace = _storage.EnterScope();
        if (_terminal.RegisterIn(_storage)?.IsOpen != true)
            return (false, "Debe haber una caja abierta para vender.");
        if (sale == null || sale.Items == null || sale.Items.Count == 0)
            return (false, "La venta debe contener al menos un producto.");
        if (sale.ClientOperationId == Guid.Empty)
            return (false, "El identificador de operación no puede ser vacío.");
        if (sale.RecordedOffline && !sale.ClientRecordedAt.HasValue)
            return (false, "Una venta sin conexión debe indicar la fecha y hora registrada en el dispositivo.");
        if (!sale.RecordedOffline && sale.ClientRecordedAt.HasValue)
            return (false, "Solo las ventas registradas sin conexión informan fecha del dispositivo.");
        if (sale.ClientRecordedAt is { } soldAt && (BusinessClock.ToUtc(soldAt) > DateTime.UtcNow.AddMinutes(5) || BusinessClock.ToUtc(soldAt) < DateTime.UtcNow.AddDays(-MaxPaperSaleDays)))
            return (false, $"La fecha de la venta tiene que ser de los últimos {MaxPaperSaleDays} días y no puede ser futura.");
        if (sale.Status != SaleStatus.Completed || sale.CancellationReason != null
            || sale.CancelledAt != null || sale.CancelledByUserId != null
            || sale.CancelledByUsername != null || sale.IsStockConsumptionReliable
            || sale.StockConsumption == null || sale.StockConsumption.Count != 0)
            return (false, "Una venta nueva no puede contener datos de cancelación o consumo de stock.");

        foreach (var item in sale.Items)
        {
            if (item == null)
                return (false, "La venta contiene un producto inválido.");

            var lineValidation = ValidateDiscount(item.DiscountType, item.DiscountValue,
                item.GrossSubtotal, $"El descuento de {item.ProductName}");
            if (!lineValidation.IsValid)
                return lineValidation;
        }

        var saleValidation = ValidateDiscount(sale.DiscountType, sale.DiscountValue,
            sale.Subtotal, "El descuento de la venta");
        if (!saleValidation.IsValid)
            return saleValidation;

        var paymentValidation = ValidatePayments(sale.Payments, sale.Total);
        if (!paymentValidation.IsValid)
            return paymentValidation;

        return checkStock ? ValidateStock(sale.Items) : (true, string.Empty);
    }

    /// <summary>
    /// Brings the cart lines to the current catalog prices and reports what changed. A line whose options no longer
    /// exist is reported and left as it is. A cart whose sale is already registered (its save failed) is not touched,
    /// so confirming it again still completes that same sale.
    /// </summary>
    public IReadOnlyList<SalePriceChange> UpdateCartPrices(Sale cart, Guid operationId)
    {
        ArgumentNullException.ThrowIfNull(cart);
        using var workspace = _storage.EnterScope();
        if (_storage.Sales.Any(s => s.ClientOperationId == operationId)) return [];

        var changes = new List<SalePriceChange>();
        foreach (var item in cart.Items)
        {
            if (PriceChangeOf(item) is not { } change) continue;
            changes.Add(change);
            if (change.NewPrice is not { } price) continue;
            item.Price = price;
            item.SelectedOptionsSummary = change.NewOptionsSummary;
        }
        return changes;
    }

    // Null when the line has the current price. Missing products are reported by the stock validation.
    private SalePriceChange? PriceChangeOf(SaleItem item)
    {
        var product = _storage.Products.FirstOrDefault(p => p != null && p.Id == item.ProductId);
        if (product == null) return null;
        if (!ProductOptionRules.TryPriceSummary(product, item.SelectedOptionsSummary, out var price, out var summary))
            return new SalePriceChange(product.Name, item.Price, null, null);
        return price == item.Price ? null : new SalePriceChange(product.Name, item.Price, price, summary);
    }

    /// <summary>The supervisor who allows the discounts of the sale, or null when the operator can give them alone.</summary>
    internal User? RequireDiscountAuthorization(Sale sale, User? operatorUser, User? seller, User? supervisorAuthorizer)
    {
        if (!RequiresSupervisorDiscountAuthorization(sale, operatorUser ?? seller)) return null;
        if (supervisorAuthorizer == null)
            throw new UnauthorizedAccessException("Este descuento supera el máximo permitido para el operador y requiere PIN de supervisor.");

        var liveSupervisor = _storage.FindLiveUser(supervisorAuthorizer);
        if (liveSupervisor == null ||
            !RolePermissions.HasPermission(liveSupervisor.Role, Permission.AuthorizeSupervisorAction) ||
            (operatorUser != null && liveSupervisor.BusinessId != operatorUser.BusinessId))
        {
            throw new UnauthorizedAccessException("El supervisor que autoriza el descuento no es válido o no tiene permiso.");
        }
        return liveSupervisor;
    }

    public bool RequiresSupervisorDiscountAuthorization(Sale? sale, User? seller)
    {
        using var workspace = _storage.EnterScope();
        var operational = _storage.BusinessSettings?.Operational;
        if (operational == null || !operational.RequireSupervisorPinForDiscounts || sale == null || sale.Items.Count == 0)
        {
            return false;
        }

        var liveSeller = seller != null ? _storage.FindLiveUser(seller) ?? seller : null;
        if (liveSeller != null && RolePermissions.HasPermission(liveSeller.Role, Permission.AuthorizeSupervisorAction))
        {
            return false;
        }

        var maxPct = Math.Max(0m, operational.MaxCashierDiscountPercent);
        foreach (var item in sale.Items)
        {
            if (item == null) continue;
            if (ExceedsCashierDiscountLimit(item.DiscountType, item.DiscountValue, item.GrossSubtotal, item.DiscountAmount, maxPct))
            {
                return true;
            }
        }

        if (ExceedsCashierDiscountLimit(sale.DiscountType, sale.DiscountValue, sale.Subtotal, sale.DiscountAmount, maxPct))
        {
            return true;
        }

        var grossTotal = sale.Items.Sum(i => i?.GrossSubtotal ?? 0m);
        var totalDiscount = sale.Items.Sum(i => i?.DiscountAmount ?? 0m) + sale.DiscountAmount;
        return totalDiscount > 0m && (grossTotal <= 0m || totalDiscount * 100m > grossTotal * maxPct);
    }

    private static bool ExceedsCashierDiscountLimit(
        DiscountType type,
        decimal value,
        decimal baseAmount,
        decimal discountAmount,
        decimal maxPercent)
    {
        if (type == DiscountType.None || discountAmount <= 0m)
        {
            return false;
        }

        if (type == DiscountType.Percentage)
        {
            return value > maxPercent;
        }

        return baseAmount <= 0m || discountAmount * 100m > baseAmount * maxPercent;
    }

    // La misma regla se usa para el estado provisional del POS y para Add(), sin mutaciones.
    public static (bool IsValid, string ErrorMessage) ValidatePayments(List<SalePayment>? payments, decimal total)
    {
        if (payments == null)
            return (false, "La colección de pagos de la venta es inválida.");

        if (total == 0m)
            return payments.Count == 0
                ? (true, string.Empty)
                : (false, "Una venta con total cero no debe contener pagos.");

        if (total < 0m || payments.Count == 0)
            return (false, "La venta debe contener pagos por el total final.");

        var methods = new HashSet<PaymentMethod>();
        decimal assigned = 0m;
        foreach (var payment in payments)
        {
            if (payment == null || !Enum.IsDefined(typeof(PaymentMethod), payment.PaymentMethod))
                return (false, "El medio de pago de la venta es inválido.");
            if (!methods.Add(payment.PaymentMethod))
                return (false, "No se puede repetir un medio de pago en la venta.");
            if (payment.Amount <= 0m)
                return (false, "Cada importe de pago debe ser positivo.");

            if (payment.PaymentMethod == PaymentMethod.Cash)
            {
                if (!payment.ReceivedAmount.HasValue || payment.ReceivedAmount.Value < payment.Amount)
                    return (false, "El efectivo recibido debe ser igual o mayor al importe aplicado en efectivo.");
            }
            else if (payment.ReceivedAmount.HasValue)
                return (false, "El efectivo recibido sólo corresponde a pagos en efectivo.");
            if (payment.TipAmount < 0m || (payment.TipAmount > 0m && payment.PaymentMethod == PaymentMethod.Cash))
                return (false, "La propina debe ser positiva y no se registra cuando es en efectivo.");

            try
            {
                assigned = checked(assigned + payment.Amount);
            }
            catch (OverflowException)
            {
                return (false, "La suma de pagos supera el importe permitido.");
            }
        }

        return assigned == total
            ? (true, string.Empty)
            : (false, "La suma de pagos debe ser exactamente igual al total final de la venta.");
    }

    // Compartido por checkout y los candidatos de edición del POS, sin mutar estado.
    public static (bool IsValid, string ErrorMessage) ValidateDiscount(
        DiscountType type, decimal value, decimal applicableBase, string description)
    {
        if (value < 0m)
            return (false, $"{description} no puede ser negativo.");

        switch (type)
        {
            case DiscountType.None:
                if (value != 0m)
                    return (false, $"{description} debe tener valor cero si no se aplica descuento.");
                break;
            case DiscountType.Percentage:
                if (value > 100m)
                    return (false, $"{description} no puede superar el 100%.");
                break;
            case DiscountType.Fixed:
                if (value > applicableBase)
                    return (false, $"{description} no puede superar el subtotal aplicable.");
                break;
            default:
                return (false, $"{description} tiene un tipo inválido.");
        }

        return (true, string.Empty);
    }

    // Validate checkout eligibility before the existing recipe-based stock checks.
    public (bool IsValid, string ErrorMessage) ValidateStock(List<SaleItem> items)
    {
        using var workspace = _storage.EnterScope();
        if (items == null || items.Count == 0)
            return (false, "La venta debe contener al menos un producto.");

        foreach (var item in items)
        {
            if (item == null || item.Quantity <= 0)
                return (false, "La cantidad de cada producto debe ser un entero positivo.");

            // Resolve current catalog state, not the cart's product snapshot.
            var product = _storage.Products.FirstOrDefault(p => p.Id == item.ProductId);
            if (product == null)
                return (false, "Uno de los productos de la venta ya no existe.");

            if (!product.IsActive)
                return (false, $"El producto {product.Name} está inactivo y no se puede vender.");
        }

        if (_recipeService == null || _ingredientService == null)
            return (true, string.Empty); // Sin validación si no hay servicios

        // Requirements are aggregated per ingredient across all lines (S9): two lines sharing an ingredient
        // must fit in its stock together, not one by one.
        var needed = new Dictionary<int, decimal>();
        try
        {
            foreach (var (_, ingredient, quantity) in RecipeRequirements(items))
            {
                if (quantity <= 0m)
                    return (false, "La receta contiene una cantidad de ingrediente no positiva.");

                var total = checked(needed.GetValueOrDefault(ingredient.Id) + quantity);
                needed[ingredient.Id] = total;
                if (ingredient.CurrentStock < total)
                    return (false, $"Stock insuficiente de {ingredient.Name}. Disponible: {ingredient.CurrentStock} {ingredient.Unit}");
            }
        }
        catch (OverflowException)
        {
            return (false, "La cantidad de ingredientes requerida supera el límite permitido.");
        }

        return (true, string.Empty);
    }

    // ---- Orders: their ingredients leave the stock when they are sent to the kitchen, not when they are charged ----

    /// <summary>
    /// Brings the stock to what the order says: discounts its ingredients once, and gives them back when it is cancelled.
    /// What the kitchen had already started is recorded as waste. It compares against the movements of each line, so
    /// repeating it changes nothing.
    /// </summary>
    internal void SettleOrderStock(Order order)
    {
        lock (_storage.SyncRoot)
        {
            // Cancelled before the kitchen got it: nothing left the stock.
            if (_ingredientService == null || order.ReleaseAtUtc > order.CancelledAtUtc) return;
            var label = $"Pedido {order.Number} · {order.Reference}";
            var actorId = order.CancelledByUserId ?? order.Lines.LastOrDefault(l => l.RemovedByUserId != null)?.RemovedByUserId ?? order.TakenByUserId;
            var actor = _storage.Users.FirstOrDefault(u => u.Id == actorId);
            var lineIds = order.Lines.Select(l => l.Id).ToHashSet();
            var recorded = _storage.StockMovements.Where(m => m.OrderLineId is int id && lineIds.Contains(id)).ToLookup(m => m.OrderLineId!.Value);
            var requests = new List<StockMovementRequest>();

            foreach (var line in order.Lines)
            {
                void Add(StockMovementType type, int ingredientId, decimal quantity, string reason) => requests.Add(new StockMovementRequest
                {
                    Type = type, IngredientId = ingredientId, Quantity = quantity, Reason = reason, OrderLineId = line.Id, AllowNegativeStock = true,
                    WasteCategory = type == StockMovementType.Waste ? WasteCategory.ErrorDePreparacion : null
                });

                var movements = recorded[line.Id].ToList();
                var consumed = movements.Where(m => m.Type == StockMovementType.SaleConsumption)
                    .GroupBy(m => m.IngredientId).ToDictionary(g => g.Key, g => -g.Sum(m => m.Quantity));
                if (movements.Count == 0)
                {
                    consumed = RecipeRequirements([new SaleItem { ProductId = line.ProductId, ProductName = line.ProductName, Quantity = line.Quantity }])
                        .Where(r => r.Quantity > 0m).GroupBy(r => r.Ingredient.Id).ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity));
                    foreach (var (ingredientId, quantity) in consumed)
                        Add(StockMovementType.SaleConsumption, ingredientId, -quantity, label);
                }
                var removed = order.CancelledAtUtc != null ? line.Quantity : line.RemovedQuantity;
                if (removed == 0) continue;

                var returned = movements.Where(m => m.Type == StockMovementType.SaleCancellationReturn)
                    .GroupBy(m => m.IngredientId).ToDictionary(g => g.Key, g => g.Sum(m => m.Quantity));
                var motive = line.RemovedQuantity > 0 ? $"quitado, {line.RemovalReason}" : "cancelado";
                var prepared = order.KitchenAlreadyTold || order.DeliveredAtUtc != null || line.Status is PreparationStatus.InPreparation or PreparationStatus.Ready;
                // A deleted ingredient has no stock to give back.
                foreach (var (ingredientId, total) in consumed.Where(c => _storage.Ingredients.Any(i => i.Id == c.Key)))
                {
                    var quantity = (removed == line.Quantity ? total : Math.Round(total * removed / line.Quantity, 4))
                        - returned.GetValueOrDefault(ingredientId);
                    // Less than what the database can store.
                    if (quantity < 0.0001m) continue;
                    Add(StockMovementType.SaleCancellationReturn, ingredientId, quantity, $"{label}: {motive}");
                    if (prepared) Add(StockMovementType.Waste, ingredientId, -quantity, $"{label}: {motive}, después de empezar a prepararlo");
                }
            }

            if (requests.Count > 0)
                _ingredientService.Commit(_ingredientService.Prepare(requests, actor, BusinessClock.Now));
            // Also without changes: the previous attempt may have failed while saving them.
            _storage.SaveToFile();
        }
    }

    // Linked products resolve strictly by RecipeId; legacy products without RecipeId fall back to exact product name.
    // Ingredient quantities are divided by Yield (portions per batch) so a sale deducts per-unit consumption.
    private Recipe? ResolveRecipe(int productId, string productName)
    {
        var product = productId > 0 ? _storage.Products.FirstOrDefault(p => p.Id == productId) : null;
        if (product?.RecipeId is int recipeId)
            return _storage.Recipes.FirstOrDefault(r => r.Id == recipeId);

        return _storage.Recipes.FirstOrDefault(r => r.Name == productName);
    }

    private IEnumerable<(SaleItem Item, Ingredient Ingredient, decimal Quantity)> RecipeRequirements(IEnumerable<SaleItem> items)
    {
        foreach (var item in items)
        {
            var recipe = ResolveRecipe(item.ProductId, item.ProductName);
            if (recipe == null) continue;

            foreach (var (ingredient, quantity) in ExpandRecipeRequirements(recipe, item.Quantity, new HashSet<int>()))
            {
                yield return (item, ingredient, quantity);
            }
        }
    }

    /// <summary>What selling these items takes from the stock. The caller holds the workspace.</summary>
    internal IReadOnlyList<(Ingredient Ingredient, decimal Quantity)> RequirementsOf(IEnumerable<SaleItem> items) =>
        RecipeRequirements(items).Select(r => (r.Ingredient, r.Quantity)).ToList();

    /// <summary>What preparing those portions takes, even if the recipe has stock of its own. The caller holds the workspace.</summary>
    internal IReadOnlyList<(Ingredient Ingredient, decimal Quantity)> RequirementsToPrepare(Recipe recipe, decimal portions) =>
        ExpandRecipeRequirements(recipe, portions, [], preparing: true).ToList();

    private IEnumerable<(Ingredient Ingredient, decimal Quantity)> ExpandRecipeRequirements(
        Recipe recipe,
        decimal portionsNeeded,
        HashSet<int> visiting,
        bool preparing = false)
    {
        if (portionsNeeded <= 0m) yield break;
        // Prepared in advance: its ingredients already left the stock.
        if (!preparing && _storage.Ingredients.FirstOrDefault(i => i.RecipeId == recipe.Id && i.IsActive) is { } prepared)
        {
            yield return (prepared, portionsNeeded);
            yield break;
        }
        if (recipe.Id > 0 && !visiting.Add(recipe.Id)) yield break;

        try
        {
            var effectiveYield = recipe.WastePercent is >= 0m and < 100m
                ? RecipeCostMath.EffectiveYield(recipe.Yield, recipe.WastePercent)
                : (recipe.Yield > 0 ? (decimal)recipe.Yield : 1m);
            if (effectiveYield <= 0m) yield break;

            var batchFactor = portionsNeeded / effectiveYield;

            foreach (var recipeIngredient in recipe.Ingredients ?? [])
            {
                if (recipeIngredient == null) continue;
                var ingredient = _storage.Ingredients.FirstOrDefault(i => i.Id == recipeIngredient.IngredientId);
                if (ingredient == null) continue;

                var grossQuantity = recipeIngredient.WastePercent is >= 0m and < 100m
                    ? RecipeCostMath.ApplyWaste(recipeIngredient.Quantity, recipeIngredient.WastePercent)
                    : recipeIngredient.Quantity;
                var quantity = UnitConverter.Convert(
                    grossQuantity * batchFactor,
                    recipeIngredient.Unit,
                    ingredient.Unit);
                if (quantity == null) continue;
                yield return (ingredient, quantity.Value);
            }

            foreach (var sub in recipe.SubRecipes ?? [])
            {
                if (sub == null || sub.Quantity <= 0m) continue;
                var child = _storage.Recipes.FirstOrDefault(r => r.Id == sub.SubRecipeId);
                if (child == null) continue;

                var grossPortions = sub.WastePercent is >= 0m and < 100m
                    ? RecipeCostMath.ApplyWaste(sub.Quantity, sub.WastePercent)
                    : sub.Quantity;
                var childPortions = grossPortions * batchFactor;

                foreach (var entry in ExpandRecipeRequirements(child, childPortions, visiting))
                {
                    yield return entry;
                }
            }
        }
        finally
        {
            if (recipe.Id > 0) visiting.Remove(recipe.Id);
        }
    }

    // ---- POS availability (S8): read-only; built on RecipeRequirements so it cannot drift from checkout ----

    /// <summary>
    /// How many more units of <paramref name="product"/> fit in the recipe stock once the cart's lines are reserved.
    /// Products without a matching recipe are unlimited. Checkout still validates atomically (<see cref="ValidateStock"/>).
    /// </summary>
    public ProductAvailability GetAvailability(IReadOnlyList<SaleItem> cart, Product product) =>
        CapacityFor(product.Id, product.Name, (cart ?? Array.Empty<SaleItem>()).Where(i => i != null));

    /// <summary>
    /// Largest quantity <paramref name="item"/> may have: what is left after the OTHER cart lines reserve their stock.
    /// The cart line(s) of the same product (same reference or ProductId) are ignored, so a copy being edited
    /// is capped like the line it replaces. Null = no cap (no matching recipe).
    /// </summary>
    public int? GetMaxQuantity(IReadOnlyList<SaleItem> cart, SaleItem item)
    {
        var others = (cart ?? Array.Empty<SaleItem>())
            .Where(i => i != null
                && !ReferenceEquals(i, item)
                && (i.ProductId != item.ProductId
                    || !string.Equals(i.SelectedOptionsSummary, item.SelectedOptionsSummary, StringComparison.Ordinal)));
        return CapacityFor(item.ProductId, item.ProductName, others).MaxAdditionalUnits;
    }

    private ProductAvailability CapacityFor(int productId, string productName, IEnumerable<SaleItem> reservingLines)
    {
        using var workspace = _storage.EnterScope();
        if (_recipeService == null || _ingredientService == null)
            return ProductAvailability.Unlimited;

        try
        {
            // Per-unit need of the product and what the cart reserves, both through the checkout's own rules.
            var perUnit = new List<(Ingredient Ingredient, decimal Quantity)>();
            foreach (var (_, ingredient, quantity) in RecipeRequirements(new[] { new SaleItem { ProductId = productId, ProductName = productName, Quantity = 1 } }))
            {
                var index = perUnit.FindIndex(p => p.Ingredient.Id == ingredient.Id);
                if (index < 0) perUnit.Add((ingredient, quantity));
                else perUnit[index] = (ingredient, checked(perUnit[index].Quantity + quantity));
            }
            if (perUnit.Count == 0)
                return ProductAvailability.Unlimited;

            var reserved = new Dictionary<int, decimal>();
            foreach (var (_, ingredient, quantity) in RecipeRequirements(reservingLines))
                reserved[ingredient.Id] = checked(reserved.GetValueOrDefault(ingredient.Id) + quantity);

            int? max = null;
            ProductAvailability? limiting = null;
            foreach (var (ingredient, quantity) in perUnit)
            {
                var held = reserved.GetValueOrDefault(ingredient.Id);
                ProductAvailability candidate;
                if (quantity <= 0m)
                {
                    // Checkout rejects non-positive recipe quantities, so the product can never be sold.
                    candidate = new ProductAvailability(0, ingredient.Name, held > 0m, InvalidRecipe: true);
                }
                else
                {
                    var free = ingredient.CurrentStock - held;
                    var units = free <= 0m ? 0m : Math.Floor(free / quantity);
                    var fits = (int)Math.Min(int.MaxValue, units);
                    while (fits > 0 && held + (decimal)fits * quantity > ingredient.CurrentStock)
                        fits--; // checkout's rule is the authority: never report a count it would reject
                    candidate = new ProductAvailability(fits, ingredient.Name, held > 0m);
                }
                if (max == null || candidate.MaxAdditionalUnits < max)
                {
                    max = candidate.MaxAdditionalUnits;
                    limiting = candidate;
                }
            }
            return limiting!;
        }
        catch (OverflowException)
        {
            return new ProductAvailability(0);
        }
    }

    private IngredientService RequireIngredientService() =>
        _ingredientService ?? throw new InvalidOperationException("El servicio de ingredientes no está disponible.");

    // Per-line snapshot entries and the per-ingredient totals (in order of first use) a sale deducts. Pure:
    // nothing is changed. Without the recipe/ingredient services no stock is deducted.
    private (List<(SaleItem Item, SaleStockConsumption Entry)> Lines, List<(int IngredientId, decimal Quantity)> Totals)
        PlanDeductions(List<SaleItem> items)
    {
        var lines = new List<(SaleItem Item, SaleStockConsumption Entry)>();
        var totals = new List<(int IngredientId, decimal Quantity)>();
        if (_recipeService == null || _ingredientService == null)
            return (lines, totals);

        try
        {
            foreach (var (item, ingredient, quantity) in RecipeRequirements(items))
            {
                var lineIndex = lines.FindIndex(l => ReferenceEquals(l.Item, item) && l.Entry.IngredientId == ingredient.Id);
                if (lineIndex < 0)
                {
                    lines.Add((item, new SaleStockConsumption { IngredientId = ingredient.Id, Quantity = quantity, Unit = ingredient.Unit }));
                }
                else
                {
                    lines[lineIndex].Entry.Quantity = checked(lines[lineIndex].Entry.Quantity + quantity);
                }

                var index = totals.FindIndex(t => t.IngredientId == ingredient.Id);
                if (index < 0) totals.Add((ingredient.Id, quantity));
                else totals[index] = (ingredient.Id, checked(totals[index].Quantity + quantity));
            }
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException("La cantidad de ingredientes requerida supera el límite permitido.");
        }
        return (lines, totals);
    }

    // ---- Refunds (money returned) are separate from cancellation (sale voided): S9 ----

    public IReadOnlyList<SaleRefund> GetRefunds(int saleId)
    {
        using var workspace = _storage.EnterScope();
        return RefundsOf(saleId)
        .Select(r => r.Clone()).ToList().AsReadOnly();
    }

    // Derived from the sale and its refunds; never persisted.
    public static SaleDisplayStatus GetDisplayStatus(Sale sale, IEnumerable<SaleRefund>? refunds)
    {
        if (sale.Status == SaleStatus.Cancelled) return SaleDisplayStatus.Cancelled;
        var mine = refunds?.Where(r => r != null && r.SaleId == sale.Id).ToList() ?? new List<SaleRefund>();
        if (mine.Count == 0) return SaleDisplayStatus.Collected;
        var units = RefundedUnits(sale, mine);
        var everythingRefunded = sale.Items != null
            && sale.Items.Select((item, index) => item == null || item.Quantity - units[index] <= 0).All(done => done);
        return everythingRefunded ? SaleDisplayStatus.Refunded : SaleDisplayStatus.PartiallyRefunded;
    }

    public SaleDisplayStatus? GetDisplayStatus(int saleId)
    {
        using var workspace = _storage.EnterScope();
        var sale = _storage.Sales.FirstOrDefault(s => s != null && s.Id == saleId);
        return sale == null ? null : GetDisplayStatus(sale, RefundsOf(saleId));
    }

    public static string GetDisplayStatusLabel(SaleDisplayStatus status) => status switch
    {
        SaleDisplayStatus.Collected => "Cobrada",
        SaleDisplayStatus.Cancelled => "Anulada",
        SaleDisplayStatus.PartiallyRefunded => "Parcialmente devuelta",
        SaleDisplayStatus.Refunded => "Devuelta",
        _ => "Estado desconocido"
    };

    // Remaining refundable units/amount per line and per payment method; null when the sale does not exist.
    public SaleRefundability? GetRefundability(int saleId)
    {
        using var workspace = _storage.EnterScope();
        var sale = _storage.Sales.FirstOrDefault(s => s != null && s.Id == saleId);
        if (sale == null) return null;
        var mine = RefundsOf(saleId);
        var units = RefundedUnits(sale, mine);
        var paid = PaidByMethod(sale);
        var refunded = RefundedByMethod(mine);
        var lines = (sale.Items ?? new List<SaleItem>()).Select((item, index) => new SaleRefundLineStatus(
            index, item?.ProductName ?? string.Empty, item?.Quantity ?? 0, units[index],
            sale.IsStockConsumptionReliable && item?.StockConsumption != null));
        var methods = Enum.GetValues<PaymentMethod>()
            .Where(m => paid.GetValueOrDefault(m) > 0m || refunded.GetValueOrDefault(m) > 0m)
            .Select(m => new SaleRefundMethodStatus(m, paid.GetValueOrDefault(m), refunded.GetValueOrDefault(m)));
        return new SaleRefundability(saleId, GetDisplayStatus(sale, mine), sale.Total,
            mine.Sum(r => r.Total), lines, methods);
    }

    // Computes the amounts a refund of these lines would have, without any mutation.
    public SaleRefundPreview PreviewRefund(int saleId, IEnumerable<SaleRefundLine>? lines)
    {
        using var workspace = _storage.EnterScope();
        var sale = FindRefundableSale(saleId);
        var (computed, total) = ComputeRefund(sale, lines);
        return new SaleRefundPreview(computed, total);
    }

    // Every rejection happens before the single mutation block at the end.
    public SaleRefund Refund(int saleId, string? reason, IEnumerable<SaleRefundLine>? lines,
        IEnumerable<SaleRefundPayment>? payments, User? actor)
        => Refund(saleId, reason, lines, payments, actor, clientOperationId: null);

    public SaleRefund Refund(int saleId, string? reason, IEnumerable<SaleRefundLine>? lines,
        IEnumerable<SaleRefundPayment>? payments, User? actor, Guid? clientOperationId)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        lock (_storage.SyncRoot)
            return RefundCore(saleId, reason, lines, payments, actor, clientOperationId);
    }

    private SaleRefund RefundCore(int saleId, string? reason, IEnumerable<SaleRefundLine>? lines,
        IEnumerable<SaleRefundPayment>? payments, User? actor, Guid? clientOperationId)
    {
        if (clientOperationId == Guid.Empty)
            throw new InvalidOperationException("El identificador de operación no puede ser vacío.");

        var user = _storage.RequireLivePermission(actor, Permission.CancelOrRefundSale);

        if (clientOperationId is Guid opId)
        {
            var existing = _storage.SaleRefunds.FirstOrDefault(r => r.ClientOperationId == opId);
            if (existing != null)
            {
                var incomingHash = OperationFingerprint.ForSaleRefund(saleId, reason, lines, payments);
                var storedHash = OperationFingerprint.ForSaleRefund(existing.SaleId, existing.Reason, existing.Lines, existing.Payments);
                if (!string.Equals(incomingHash, storedHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("El identificador de operación ya fue utilizado para otra operación distinta.");

                // Stores the first attempt if its save had failed; otherwise there is nothing to write.
                _storage.SaveToFile();
                return existing.Clone();
            }
        }

        var sale = FindRefundableSale(saleId);
        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
            throw new InvalidOperationException("Debe indicar un motivo de devolución.");

        var (refundLines, total) = ComputeRefund(sale, lines);
        var refundPayments = ValidateRefundPayments(sale, payments, total);
        var restock = PlanRestock(sale, refundLines);

        var cashAmount = refundPayments.Where(p => p.PaymentMethod == PaymentMethod.Cash).Sum(p => p.Amount);
        var register = _terminal.OpenRegisterIn(_storage);
        if (cashAmount > 0m)
            RequireDrawerCash(cashAmount, "Debe haber una caja abierta para devolver efectivo.");
        _storage.EnsureSaleRefundCapacity();

        var now = BusinessClock.Now;
        var batch = restock.Count == 0 ? null : RequireIngredientService().Prepare(restock.Select(r =>
            new StockMovementRequest { IngredientId = r.Ingredient.Id, Type = StockMovementType.RefundReturn,
                Quantity = r.Quantity, Reason = trimmedReason, SaleId = sale.Id }).ToList(), user, now);

        var refund = new SaleRefund
        {
            Id = _storage.GetNextSaleRefundId(), SaleId = sale.Id, Date = now,
            UserId = user.Id, Username = user.Username, Reason = trimmedReason,
            CashRegisterId = register?.Id, Lines = refundLines, Payments = refundPayments, Total = total,
            ClientOperationId = clientOperationId
        };
        _storage.SaleRefunds.Add(refund);
        if (batch != null)
        {
            foreach (var movement in batch.Movements)
                movement.RefundId = refund.Id;
            _ingredientService!.Commit(batch);
        }
        if (cashAmount > 0m)
            _storage.CashMovements.Add(new CashMovement
            {
                Id = _storage.GetNextCashMovementId(), CashRegisterId = register!.Id, Date = refund.Date,
                Type = CashMovementType.Refund, Amount = cashAmount, SaleId = sale.Id,
                UserId = user.Id, Username = user.Username, Reason = trimmedReason
            });
        _storage.SaveToFile();
        return refund.Clone();
    }

    private List<SaleRefund> RefundsOf(int saleId) => _storage.SaleRefunds
        .Where(r => r != null && r.SaleId == saleId).OrderBy(r => r.Id).ToList();

    private Sale FindRefundableSale(int saleId)
    {
        var sale = _storage.Sales.FirstOrDefault(s => s != null && s.Id == saleId)
            ?? throw new InvalidOperationException("La venta no existe.");
        if (sale.Status != SaleStatus.Completed)
            throw new InvalidOperationException("La venta anulada no admite devoluciones.");
        return sale;
    }

    private static int[] RefundedUnits(Sale sale, IEnumerable<SaleRefund> refunds)
    {
        var units = new int[sale.Items?.Count ?? 0];
        foreach (var line in refunds.SelectMany(r => r.Lines))
            if (line != null && line.SaleItemIndex >= 0 && line.SaleItemIndex < units.Length)
                units[line.SaleItemIndex] += line.Quantity;
        return units;
    }

    private static Dictionary<PaymentMethod, decimal> PaidByMethod(Sale sale)
    {
        var paid = new Dictionary<PaymentMethod, decimal>();
        foreach (var payment in sale.Payments ?? new List<SalePayment>())
            if (payment != null && Enum.IsDefined(typeof(PaymentMethod), payment.PaymentMethod) && payment.Amount > 0m)
                paid[payment.PaymentMethod] = paid.GetValueOrDefault(payment.PaymentMethod) + payment.Amount;
        return paid;
    }

    private static Dictionary<PaymentMethod, decimal> RefundedByMethod(IEnumerable<SaleRefund> refunds)
    {
        var refunded = new Dictionary<PaymentMethod, decimal>();
        foreach (var payment in refunds.SelectMany(r => r.Payments))
            refunded[payment.PaymentMethod] = refunded.GetValueOrDefault(payment.PaymentMethod) + payment.Amount;
        return refunded;
    }

    // Line amount = line subtotal * q / quantity, prorated by the sale discount (Total / Subtotal), rounded to cents.
    // A refund covering all remaining units takes the exact remaining refundable amount, so cumulative refunds
    // equal the sale total; no refund can exceed what is still refundable.
    private (List<SaleRefundLine> Lines, decimal Total) ComputeRefund(Sale sale, IEnumerable<SaleRefundLine>? requested)
    {
        var input = requested?.ToList();
        if (input == null || input.Count == 0)
            throw new InvalidOperationException("Debe indicar al menos una línea a devolver.");
        if (sale.Items == null || sale.Items.Count == 0 || sale.Items.Any(i => i == null || i.Quantity <= 0))
            throw new InvalidOperationException("La venta contiene líneas inválidas; no admite devoluciones.");

        var mine = RefundsOf(sale.Id);
        var units = RefundedUnits(sale, mine);
        var requestedUnits = new int[sale.Items.Count];
        var result = new List<SaleRefundLine>();
        var seen = new HashSet<int>();
        try
        {
            var subtotal = sale.Subtotal;
            var saleTotal = sale.Total;
            foreach (var line in input)
            {
                if (line == null || line.SaleItemIndex < 0 || line.SaleItemIndex >= sale.Items.Count)
                    throw new InvalidOperationException("La línea a devolver no existe en la venta.");
                if (!seen.Add(line.SaleItemIndex))
                    throw new InvalidOperationException("No se puede repetir una línea en la devolución.");
                if (line.Quantity <= 0)
                    throw new InvalidOperationException("La cantidad a devolver debe ser un entero positivo.");
                if (!Enum.IsDefined(typeof(RefundDisposition), line.Disposition))
                    throw new InvalidOperationException("El destino de la mercadería devuelta es inválido.");
                var item = sale.Items[line.SaleItemIndex];
                if (line.Quantity > item.Quantity - units[line.SaleItemIndex])
                    throw new InvalidOperationException(
                        $"La cantidad supera las unidades pendientes de devolución de {item.ProductName}.");

                requestedUnits[line.SaleItemIndex] = line.Quantity;
                var amount = subtotal == 0m ? 0m : Math.Round(
                    item.Subtotal * line.Quantity * saleTotal / (item.Quantity * subtotal),
                    2, MidpointRounding.AwayFromZero);
                result.Add(new SaleRefundLine
                {
                    SaleItemIndex = line.SaleItemIndex, Quantity = line.Quantity,
                    Disposition = line.Disposition, Amount = amount
                });
            }

            var remaining = Math.Max(0m, saleTotal - mine.Sum(r => r.Total));
            var sum = result.Sum(l => l.Amount);
            var coversEverything = Enumerable.Range(0, sale.Items.Count)
                .All(i => sale.Items[i].Quantity - units[i] - requestedUnits[i] == 0);
            var target = coversEverything ? remaining : Math.Min(sum, remaining);
            var difference = target - sum;
            if (difference > 0m)
                result.OrderByDescending(l => l.Amount).First().Amount += difference;
            else if (difference < 0m)
                foreach (var line in result.OrderByDescending(l => l.Amount))
                {
                    var cut = Math.Min(line.Amount, -difference);
                    line.Amount -= cut;
                    difference += cut;
                    if (difference == 0m) break;
                }
            return (result, target);
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException("El importe de la devolución supera el límite permitido.");
        }
    }

    // The caller assigns the amounts; they must add up exactly and stay within what each method collected.
    private List<SaleRefundPayment> ValidateRefundPayments(Sale sale, IEnumerable<SaleRefundPayment>? payments, decimal total)
    {
        if (payments == null)
            throw new InvalidOperationException("Debe indicar el método e importe reintegrado.");
        var paid = PaidByMethod(sale);
        var refunded = RefundedByMethod(RefundsOf(sale.Id));
        var methods = new HashSet<PaymentMethod>();
        var result = new List<SaleRefundPayment>();
        decimal assigned = 0m;
        foreach (var payment in payments)
        {
            if (payment == null || !Enum.IsDefined(typeof(PaymentMethod), payment.PaymentMethod))
                throw new InvalidOperationException("El medio de pago de la devolución es inválido.");
            if (!methods.Add(payment.PaymentMethod))
                throw new InvalidOperationException("No se puede repetir un medio de pago en la devolución.");
            if (payment.Amount <= 0m)
                throw new InvalidOperationException("Cada importe devuelto debe ser positivo.");
            var cap = Math.Max(0m, paid.GetValueOrDefault(payment.PaymentMethod) - refunded.GetValueOrDefault(payment.PaymentMethod));
            if (payment.Amount > cap)
                throw new InvalidOperationException(
                    $"El importe devuelto en {PaymentMethodLabel(payment.PaymentMethod)} supera lo cobrado con ese medio que aún no se devolvió ({cap}).");
            try { assigned = checked(assigned + payment.Amount); }
            catch (OverflowException) { throw new InvalidOperationException("La suma de importes devueltos supera el importe permitido."); }
            result.Add(payment.Clone());
        }
        if (assigned != total)
            throw new InvalidOperationException("La suma de los importes devueltos debe ser exactamente igual al total de la devolución.");
        return result;
    }

    // Restock needs a valid per-line snapshot; everything is validated before any ingredient changes.
    private List<(Ingredient Ingredient, decimal Quantity)> PlanRestock(Sale sale, List<SaleRefundLine> lines)
    {
        var additions = new Dictionary<int, (Ingredient Ingredient, decimal Quantity)>();
        foreach (var line in lines.Where(l => l.Disposition == RefundDisposition.Restock))
        {
            var item = sale.Items[line.SaleItemIndex];
            if (!sale.IsStockConsumptionReliable || item.StockConsumption == null)
                throw new InvalidOperationException(
                    $"La línea {item.ProductName} no tiene registro de consumo de stock; sólo puede devolverse como merma.");
            foreach (var entry in item.StockConsumption)
            {
                if (entry == null || entry.IngredientId <= 0 || entry.Quantity <= 0m
                    || string.IsNullOrWhiteSpace(entry.Unit))
                    throw new InvalidOperationException("El registro de stock consumido es inválido.");
                var ingredient = _storage.Ingredients.FirstOrDefault(i => i.Id == entry.IngredientId);
                // Same rule as a cancellation: a deleted ingredient is skipped (nothing to restock, no movement).
                if (ingredient == null) continue;
                if (ingredient.Unit != entry.Unit)
                    throw new InvalidOperationException("El ingrediente cambió de unidad.");
                try
                {
                    var quantity = checked(entry.Quantity * line.Quantity / item.Quantity);
                    var previous = additions.TryGetValue(ingredient.Id, out var current) ? current.Quantity : 0m;
                    additions[ingredient.Id] = (ingredient, checked(previous + quantity));
                }
                catch (OverflowException)
                {
                    throw new InvalidOperationException("El stock a restaurar supera el límite permitido.");
                }
            }
        }
        foreach (var addition in additions.Values)
        {
            try { _ = checked(addition.Ingredient.CurrentStock + addition.Quantity); }
            catch (OverflowException) { throw new InvalidOperationException("El stock a restaurar supera el límite permitido."); }
        }
        return additions.Values.ToList();
    }

    private static string PaymentMethodLabel(PaymentMethod method) => method switch
    {
        PaymentMethod.Cash => "Efectivo",
        PaymentMethod.DebitCard => "Tarjeta de débito",
        PaymentMethod.CreditCard => "Tarjeta de crédito",
        PaymentMethod.Transfer => "Transferencia",
        PaymentMethod.MercadoPago => "Mercado Pago",
        _ => "Otro"
    };

    public decimal GetTodayTotal()
    {
        return GetToday().Sum(s => s.Total);
    }

    // Reporting (S13): sales by sale date, refunds by refund date; read-only and never persisted.
    public SalesReport GetTodayReport() => GetReport(CurrentBusinessDay);

    /// <summary>The working day in progress, which can end after midnight.</summary>
    public DateTime CurrentBusinessDay => BusinessDayOf(BusinessClock.Now);

    private DateTime BusinessDayOf(DateTime moment) =>
        (_storage.BusinessSettings.Operational ?? new()).BusinessDayOf(moment);

    public SalesReport GetReport(DateTime day)
    {
        using var workspace = _storage.EnterScope();
        var date = day.Date;
        var daySales = _storage.Sales.Where(s => s != null && BusinessDayOf(s.Date) == date).ToList();
        var completed = daySales.Where(s => s.Status == SaleStatus.Completed).ToList();
        var cancelled = daySales.Where(s => s.Status == SaleStatus.Cancelled).ToList();
        var refunds = _storage.SaleRefunds.Where(r => r != null && BusinessDayOf(r.Date) == date).ToList();
        var gross = completed.Sum(s => s.Items?.Sum(i => i?.GrossSubtotal ?? 0m) ?? 0m);
        return new SalesReport(date, gross, gross - completed.Sum(s => s.Total), completed.Count,
            cancelled.Sum(s => s.Total), cancelled.Count, refunds.Sum(r => r.Total), refunds.Count);
    }

    public int GetTodayCount()
    {
        return GetToday().Count;
    }

    public (string Name, int Quantity) GetTopProduct()
    {
        return TopProductOf(GetToday());
    }

    internal static (string Name, int Quantity) TopProductOf(IEnumerable<Sale> sales)
    {
        var productSales = sales
            .SelectMany(s => s.Items)
            .GroupBy(i => i.ProductName)
            .Select(g => new { Name = g.Key, Quantity = g.Sum(i => i.Quantity) })
            .OrderByDescending(x => x.Quantity)
            .FirstOrDefault();

        return productSales != null ? (productSales.Name, productSales.Quantity) : ("Ninguno", 0);
    }
}

/// <summary>
/// Stock left for a product in the POS. <see cref="MaxAdditionalUnits"/> null = unlimited (no matching recipe);
/// 0 = blocked. <see cref="LimitingIngredient"/> is the tightest ingredient, <see cref="ReservedByCart"/> says
/// whether the cart already holds part of it, and <see cref="InvalidRecipe"/> flags a non-positive recipe quantity.
/// </summary>
public sealed record ProductAvailability(int? MaxAdditionalUnits, string? LimitingIngredient = null,
    bool ReservedByCart = false, bool InvalidRecipe = false)
{
    public static ProductAvailability Unlimited { get; } = new((int?)null);
    public bool IsBlocked => MaxAdditionalUnits == 0;
}
