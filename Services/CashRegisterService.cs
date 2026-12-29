using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

public class CashRegisterService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private readonly SaleService _saleService;
    private const int MaxHistoryPageSize = 50;
    private readonly CashTerminal _terminal;
    private DataStorageService _storage => _getStorage();

    public CashRegisterService(DataStorageService storage, SaleService saleService, CashTerminal? terminal = null)
    {
        _terminal = terminal ?? new CashTerminal();
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
        _saleService = saleService;
    }

    [ActivatorUtilitiesConstructor]
    public CashRegisterService(ITenantStorageAccessor storageAccessor, SaleService saleService, CashTerminal? terminal = null)
    {
        _terminal = terminal ?? new CashTerminal();
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
        _saleService = saleService;
    }

    public CashRegister? GetCurrent()
    {
        using var workspace = _storage.EnterScope();
        return _terminal.RegisterIn(_storage);
    }

    /// <summary>Collection point this device charges at.</summary>
    public string CurrentPoint
    {
        get
        {
            using var workspace = _storage.EnterScope();
            return _terminal.PointIn(_storage);
        }
    }

    public IReadOnlyList<CashPointStatus> GetPoints()
    {
        using var workspace = _storage.EnterScope();
        var selected = _terminal.PointIn(_storage);
        return CashTerminal.PointsOf(_storage)
            .Select(p => new CashPointStatus(p, _storage.RegisterAt(p) is { IsOpen: true } open ? open.Id : null, p == selected))
            .ToList();
    }

    /// <summary>Makes this device charge at another point. Sessions are not touched.</summary>
    public void ChoosePoint(string name)
    {
        using (_storage.EnterScope())
        {
            name = CashTerminal.PointsOf(_storage).FirstOrDefault(p => BusinessOperationalSettings.SameCashPoint(p, name))
                ?? throw new InvalidOperationException("Ese punto de cobro ya no existe.");
        }
        _terminal.Choose(name);
    }

    public bool IsOpen()
    {
        using var workspace = _storage.EnterScope();
        return _terminal.RegisterIn(_storage)?.IsOpen ?? false;
    }

    public decimal GetCashInflow(int registerId)
    {
        using var workspace = _storage.EnterScope();
        return _storage.GetCashInflow(registerId);
    }

    public decimal GetExpectedCash(int registerId)
    {
        using var workspace = _storage.EnterScope();
        return _storage.GetExpectedCash(registerId);
    }

    // Copies protect the append-only ledger even though the existing model is mutable.
    public IReadOnlyList<CashMovement> GetCurrentMovements()
    {
        using var workspace = _storage.EnterScope();
        var registerId = _terminal.RegisterIn(_storage)?.Id;
        return registerId.HasValue ? GetMovements(registerId.Value) : new List<CashMovement>().AsReadOnly();
    }

    public IReadOnlyList<CashMovement> GetMovements(int registerId)
    {
        using var workspace = _storage.EnterScope();
        return _storage.CashMovements.Where(m => m.CashRegisterId == registerId)
            .Select(m => new CashMovement
            {
                Id = m.Id, CashRegisterId = m.CashRegisterId, Date = m.Date,
                Type = m.Type, Amount = m.Amount, SaleId = m.SaleId,
                UserId = m.UserId, Username = m.Username, Reason = m.Reason,
                ClientOperationId = m.ClientOperationId
            }).ToList().AsReadOnly();
    }

    // Session identity only: dates, sale status, tender and the movement ledger are not inputs.
    public CashPaymentSummary GetCurrentPaymentSummary() => GetPaymentSummary(GetCurrent()?.Id);

    public CashPaymentSummary GetPaymentSummary(int? registerId)
    {
        using var workspace = _storage.EnterScope();
        var amounts = Enum.GetValues<PaymentMethod>().ToDictionary(method => method, _ => 0m);
        var refunded = Enum.GetValues<PaymentMethod>().ToDictionary(method => method, _ => 0m);
        decimal refundedTotal = 0m;
        var warningCounts = new Dictionary<CashPaymentWarningReason, int>();
        decimal total = 0m;
        bool unavailable = false;
        void Warn(CashPaymentWarningReason reason) =>
            warningCounts[reason] = warningCounts.GetValueOrDefault(reason) + 1;

        foreach (var sale in _storage.Sales)
        {
            if (sale == null) { Warn(CashPaymentWarningReason.UnattributedInvalidSales); continue; }
            if (!sale.CashRegisterId.HasValue) { Warn(CashPaymentWarningReason.UnlinkedHistoricalSales); continue; }
            if (!registerId.HasValue || sale.CashRegisterId != registerId) continue;

            try
            {
                var invalidReason = ValidateReceipt(sale);
                if (invalidReason.HasValue) { Warn(invalidReason.Value); continue; }
                if (unavailable) continue;
                // Validate the WHOLE sale before adding any allocation. Overflow hides all totals.
                foreach (var payment in sale.Payments)
                {
                    amounts[payment.PaymentMethod] = checked(amounts[payment.PaymentMethod] + payment.Amount);
                    total = checked(total + payment.Amount);
                }
            }
            catch (OverflowException)
            {
                unavailable = true;
                Warn(CashPaymentWarningReason.ArithmeticOverflow);
            }
        }

        // A payment on account counts in the register that received it, whichever one charged the rest of the account.
        if (registerId.HasValue && !unavailable)
        {
            var registerOf = _storage.Sales.Where(s => s != null).ToDictionary(s => s.Id, s => s.CashRegisterId);
            foreach (var payment in _storage.AccountPayments.Where(p => p.VoidedAt == null))
            {
                var countedBySale = payment.SaleId is int saleId ? registerOf.GetValueOrDefault(saleId) : null;
                var amount = (payment.CashRegisterId == registerId ? payment.Amount : 0m) - (countedBySale == registerId ? payment.Amount : 0m);
                amounts[payment.PaymentMethod] += amount;
                total += amount;
            }
        }

        // Refunds are summed by the register that booked them; a sale's receipts are never reduced.
        if (registerId.HasValue && !unavailable)
        {
            try
            {
                foreach (var refund in _storage.SaleRefunds.Where(r => r != null && r.CashRegisterId == registerId))
                    foreach (var payment in refund.Payments)
                    {
                        if (!refunded.ContainsKey(payment.PaymentMethod)) continue;
                        refunded[payment.PaymentMethod] = checked(refunded[payment.PaymentMethod] + payment.Amount);
                        refundedTotal = checked(refundedTotal + payment.Amount);
                    }
                // A voided sale returns only its cash; other methods leave no record of money going back.
                foreach (var movement in _storage.CashMovements.Where(m => m != null && m.CashRegisterId == registerId
                    && m.Type == CashMovementType.SaleCancellation))
                {
                    refunded[PaymentMethod.Cash] = checked(refunded[PaymentMethod.Cash] + movement.Amount);
                    refundedTotal = checked(refundedTotal + movement.Amount);
                }
            }
            catch (OverflowException)
            {
                unavailable = true;
                Warn(CashPaymentWarningReason.ArithmeticOverflow);
            }
        }

        var state = unavailable ? CashPaymentSummaryState.Unavailable
            : !registerId.HasValue ? CashPaymentSummaryState.NoSession
            : warningCounts.Count > 0 ? CashPaymentSummaryState.Partial : CashPaymentSummaryState.Complete;
        return new CashPaymentSummary(registerId, state,
            amounts.Select(pair => new CashPaymentRow(pair.Key, unavailable ? null : pair.Value,
                unavailable ? null : refunded[pair.Key])),
            unavailable ? null : total,
            warningCounts.Select(pair => new CashPaymentWarning(pair.Key, pair.Value)),
            unavailable ? null : refundedTotal);
    }

    // Historical receipt validation deliberately differs from checkout: no tender or catalog checks.
    private static CashPaymentWarningReason? ValidateReceipt(Sale sale)
    {
        if (sale.Items == null || sale.Items.Count == 0)
            return CashPaymentWarningReason.InvalidSaleItems;
        foreach (var item in sale.Items)
        {
            if (item == null || item.Quantity <= 0 || item.Price < 0m
                || !SaleService.ValidateDiscount(item.DiscountType, item.DiscountValue,
                    item.GrossSubtotal, "").IsValid)
                return CashPaymentWarningReason.InvalidSaleItems;
        }
        if (!SaleService.ValidateDiscount(sale.DiscountType, sale.DiscountValue, sale.Subtotal, "").IsValid)
            return CashPaymentWarningReason.InvalidSaleItems;
        var saleTotal = sale.Total; // Existing model arithmetic/precision, never a clamped malformed substitute.
        if (sale.Payments == null) return CashPaymentWarningReason.InvalidPayments;
        if (saleTotal == 0m)
            return sale.Payments.Count == 0 ? null : CashPaymentWarningReason.AllocationMismatch;
        if (sale.Payments.Count == 0) return CashPaymentWarningReason.MissingPayments;

        var methods = new HashSet<PaymentMethod>();
        decimal allocated = 0m;
        foreach (var payment in sale.Payments)
        {
            if (payment == null || !Enum.IsDefined(payment.PaymentMethod)
                || !methods.Add(payment.PaymentMethod) || payment.Amount <= 0m)
                return CashPaymentWarningReason.InvalidPayments;
            allocated = checked(allocated + payment.Amount);
        }
        return allocated == saleTotal ? null : CashPaymentWarningReason.AllocationMismatch;
    }

    public void AddManualMovement(CashMovementType type, decimal amount, string? reason, User? actor)
        => RecordManualMovement(type, amount, reason, actor, clientOperationId: null);

    public void RecordManualMovement(CashMovementType type, decimal amount, string? reason, User? actor, Guid? clientOperationId)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        lock (_storage.SyncRoot)
            RecordManualMovementCore(type, amount, reason, actor, clientOperationId);
    }

    private void RecordManualMovementCore(CashMovementType type, decimal amount, string? reason, User? actor, Guid? clientOperationId)
    {
        if (clientOperationId == Guid.Empty)
            throw new InvalidOperationException("El identificador de operación no puede ser vacío.");
        if (type != CashMovementType.Income && type != CashMovementType.Expense
            && type != CashMovementType.Withdrawal)
            throw new InvalidOperationException("El tipo de movimiento manual no es válido.");
        if (amount <= 0m)
            throw new InvalidOperationException("El monto debe ser mayor que cero.");
        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
            throw new InvalidOperationException("Debe indicar un motivo para el movimiento.");

        var user = _storage.RequireLivePermission(actor, Permission.ManageCash);

        if (clientOperationId is Guid opId)
        {
            var existing = _storage.CashMovements.FirstOrDefault(m => m.ClientOperationId == opId);
            if (existing != null)
            {
                var incomingHash = OperationFingerprint.ForCashMovement(type, amount, trimmedReason);
                var storedHash = OperationFingerprint.ForCashMovement(existing.Type, existing.Amount, existing.Reason);
                if (!string.Equals(incomingHash, storedHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("El identificador de operación ya fue utilizado para otra operación distinta.");

                // Stores the first attempt if its save had failed; otherwise there is nothing to write.
                _storage.SaveToFile();
                return;
            }
        }

        var register = _terminal.RegisterIn(_storage);
        if (register?.IsOpen != true)
            throw new InvalidOperationException("Debe haber una caja abierta para registrar movimientos.");

        try
        {
            var available = GetExpectedCash(register.Id);
            if (type != CashMovementType.Income && amount > available)
                throw new InvalidOperationException("El monto supera el efectivo disponible en caja.");
            _ = checked(available + (type == CashMovementType.Income ? amount : -amount));
            // Gross inflow may overflow even when withdrawals leave a small balance.
            if (type == CashMovementType.Income)
                _ = checked(GetCashInflow(register.Id) + amount);
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException("El saldo o ingreso de caja supera el límite permitido.");
        }
        _storage.EnsureCashMovementCapacity();

        var movement = new CashMovement
        {
            Id = _storage.GetNextCashMovementId(), Date = BusinessClock.Now,
            CashRegisterId = register.Id, Type = type, Amount = amount,
            UserId = user.Id, Username = user.Username, Reason = trimmedReason, SaleId = null,
            ClientOperationId = clientOperationId
        };
        _storage.CashMovements.Add(movement);
        _storage.SaveToFile();
    }

    // Trusted in-process boundary: the component supplies a fresh scoped actor.
    // Revalidate identity and live role without capturing scoped AuthService here.
    private User RequireLiveAdmin(User? actor) => _storage.RequireLivePermission(actor, Permission.ViewCashHistory);

    // Read-only history: nothing below saves, selects a register or touches counters.
    public CashHistoryPage GetHistory(CashHistoryFilter filter, User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        using var workspace = _storage.EnterScope();
        RequireLiveAdmin(actor);
        if (filter == null)
            throw new InvalidOperationException("Debe indicar el filtro del historial.");
        if (filter.OpenedFrom.HasValue && filter.OpenedTo.HasValue
            && filter.OpenedFrom.Value.Date > filter.OpenedTo.Value.Date)
            throw new InvalidOperationException("La fecha inicial no puede ser posterior a la fecha final.");

        var registers = _storage.CashRegisters
            .Where(r => r != null
                && (filter.Status == CashHistoryStatusFilter.All
                    || r.IsOpen == (filter.Status == CashHistoryStatusFilter.Open))
                && (!filter.OpenedFrom.HasValue || r.OpenDate.Date >= filter.OpenedFrom.Value.Date)
                && (!filter.OpenedTo.HasValue || r.OpenDate.Date <= filter.OpenedTo.Value.Date))
            .OrderByDescending(r => r.OpenDate).ThenByDescending(r => r.Id)
            .ToList();

        var pageSize = Math.Clamp(filter.PageSize, 1, MaxHistoryPageSize);
        var totalPages = (registers.Count + pageSize - 1) / pageSize;
        var page = Math.Clamp(filter.Page, 1, Math.Max(totalPages, 1));
        var entries = registers.Skip((page - 1) * pageSize).Take(pageSize).Select(BuildHistoryEntry);
        return new CashHistoryPage(entries, registers.Count, page, pageSize, totalPages);
    }

    // Stable register ID only; a missing register is a normal "not found", not an error.
    public CashHistoryDetail? GetHistoryDetail(int registerId, User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        using var workspace = _storage.EnterScope();
        RequireLiveAdmin(actor);
        var register = registerId <= 0 ? null
            : _storage.CashRegisters.FirstOrDefault(r => r != null && r.Id == registerId);
        if (register == null) return null;

        // Summaries are matched by register ID, never by date: legacy ones (null ID) stay unattributed.
        var linked = _storage.Summaries.Where(s => s != null && s.CashRegisterId == registerId)
            .Select(s => new DailySummary
            {
                Date = s.Date, TotalSales = s.TotalSales, SalesCount = s.SalesCount, TopProduct = s.TopProduct,
                TopProductQuantity = s.TopProductQuantity, InitialCash = s.InitialCash, FinalCash = s.FinalCash,
                Difference = s.Difference, CashRegisterId = s.CashRegisterId
            });
        return new CashHistoryDetail(BuildHistoryEntry(register), GetMovements(registerId),
            GetPaymentSummary(registerId), GetCount(registerId), linked, register.OpenedByUsername, register.Handovers);
    }

    // Closed sessions show what was stored at close; open ones compute expected cash from their movements.
    private CashHistoryEntry BuildHistoryEntry(CashRegister register)
    {
        decimal? expected, counted = null, difference = null;
        var unavailable = false;
        if (register.IsOpen)
        {
            try { expected = _storage.GetExpectedCash(register.Id); }
            catch (OverflowException) { expected = null; unavailable = true; }
        }
        else
        {
            expected = register.ExpectedAmount;
            counted = register.FinalAmount;
            try { difference = register.Difference; }
            catch (OverflowException) { unavailable = true; }
        }
        var hasCount = _storage.CashCounts.Any(c => c != null && c.CashRegisterId == register.Id);
        return new CashHistoryEntry(register.Id, register.PointName, register.OpenDate, register.CloseDate, register.IsOpen,
            register.InitialAmount, expected, counted, difference, hasCount, unavailable);
    }

    // The actor is optional for internal callers; when given it must be a live user allowed to manage cash.
    public void Open(decimal initialAmount, User? actor = null)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        lock (_storage.SyncRoot)
            OpenCore(initialAmount, actor);
    }

    private void OpenCore(decimal initialAmount, User? actor)
    {
        var user = actor == null ? null : _storage.RequireLivePermission(actor, Permission.ManageCash);
        _storage.OpenCashRegister(initialAmount, _terminal.PointIn(_storage), user);
    }

    /// <summary>
    /// The signed-in user receives the open session of this terminal after counting its cash. The session stays open and
    /// its balance does not change: a difference is recorded with its reason, on the person who hands it over.
    /// </summary>
    public CashHandover Receive(CashCountReview review, decimal countedAmount, string? reason, User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        lock (_storage.SyncRoot)
            return ReceiveCore(review, countedAmount, reason, actor);
    }

    private CashHandover ReceiveCore(CashCountReview review, decimal countedAmount, string? reason, User? actor)
    {
        ArgumentNullException.ThrowIfNull(review);
        var user = _storage.RequireLivePermission(actor, Permission.ManageCash);
        var register = _terminal.OpenRegisterIn(_storage)
            ?? throw new InvalidOperationException("No hay caja abierta");
        var (fromId, fromName) = register.Responsible;
        if (fromId == user.Id)
            throw new InvalidOperationException("Ya sos responsable de esta caja. Quien la recibe tiene que ingresar con su usuario.");
        if (countedAmount < 0m)
            throw new InvalidOperationException("El efectivo contado no puede ser negativo.");
        if (review.RegisterId != register.Id)
            throw new InvalidOperationException("El conteo no corresponde a la caja abierta.");
        var current = BuildReview(register);
        if (current != review)
            throw new CashCountReviewOutdatedException(current);
        var trimmedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (countedAmount != current.ExpectedAmount && trimmedReason == null)
            throw new InvalidOperationException("Debe indicar un motivo para la diferencia.");

        var handover = new CashHandover(BusinessClock.Now, fromId, fromName, user.Id, user.Username,
            current.ExpectedAmount, countedAmount, trimmedReason);
        register.AddHandover(handover);
        _storage.SaveToFile();
        return handover;
    }

    public CashCountReview GetCountReview()
    {
        using var workspace = _storage.EnterScope();
        var register = _terminal.RegisterIn(_storage);
        if (register?.IsOpen != true)
            throw new InvalidOperationException("No hay caja abierta");
        return BuildReview(register);
    }

    // The expected amount always comes from the session movements, never from the UI.
    private CashCountReview BuildReview(CashRegister register)
    {
        var movements = _storage.CashMovements.Where(m => m.CashRegisterId == register.Id).ToList();
        try
        {
            return new CashCountReview(register.Id, GetExpectedCash(register.Id), movements.Count,
                movements.Count == 0 ? 0 : movements.Max(m => m.Id));
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException("El saldo de caja supera el límite permitido.");
        }
    }

    // Pure: validates and calculates without touching any state.
    public CashCountPreview PreviewCount(IEnumerable<CashCountLineInput>? lines, decimal expectedAmount)
    {
        try
        {
            var built = CashCountCalculator.Build(lines);
            var counted = CashCountCalculator.Total(built);
            return new CashCountPreview(built, counted, expectedAmount, checked(counted - expectedAmount));
        }
        catch (OverflowException)
        {
            throw new InvalidOperationException("El conteo supera el límite permitido.");
        }
    }

    public CashCount? GetCount(int registerId)
    {
        using var workspace = _storage.EnterScope();
        return _storage.CashCounts.FirstOrDefault(c => c.CashRegisterId == registerId)?.Clone();
    }

    // Every rejection happens before the single mutation block below.
    public DailySummary Close(CashCountRequest request, User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        lock (_storage.SyncRoot)
            return CloseCore(request, actor);
    }

    private DailySummary CloseCore(CashCountRequest request, User? actor)
    {
        if (request == null)
            throw new InvalidOperationException("Debe indicar el arqueo de caja.");
        if (request.ClientOperationId == Guid.Empty)
            throw new InvalidOperationException("El identificador de operación no puede ser vacío.");
        var user = _storage.RequireLivePermission(actor, Permission.ManageCash);

        if (request.ClientOperationId is Guid opId)
        {
            var existingCount = _storage.CashCounts.FirstOrDefault(c => c.ClientOperationId == opId);
            if (existingCount != null)
            {
                var incomingHash = OperationFingerprint.ForCashClose(
                    request.Review?.RegisterId ?? 0,
                    (request.Lines ?? Array.Empty<CashCountLineInput>()).Select(l => (l.Denomination, l.Quantity)),
                    request.Reason);
                var storedHash = OperationFingerprint.ForCashClose(
                    existingCount.CashRegisterId,
                    existingCount.Lines.Select(l => (l.Denomination, l.Quantity)),
                    existingCount.Reason);
                if (!string.Equals(incomingHash, storedHash, StringComparison.Ordinal))
                    throw new InvalidOperationException("El identificador de operación ya fue utilizado para otra operación distinta.");

                // Stores the first attempt if its save had failed; otherwise there is nothing to write.
                _storage.SaveToFile();
                var existingSummary = _storage.Summaries.FirstOrDefault(s => s.CashRegisterId == existingCount.CashRegisterId);
                if (existingSummary != null)
                    return existingSummary;

                var closedRegister = _storage.CashRegisters.FirstOrDefault(r => r.Id == existingCount.CashRegisterId);
                return new DailySummary
                {
                    Date = existingCount.CountedAt.Date,
                    InitialCash = closedRegister?.InitialAmount ?? 0m,
                    FinalCash = existingCount.CountedAmount,
                    Difference = existingCount.Difference,
                    CashRegisterId = existingCount.CashRegisterId
                };
            }
        }

        var cashRegister = _terminal.RegisterIn(_storage);
        if (cashRegister == null || !cashRegister.IsOpen)
            throw new InvalidOperationException("No hay caja abierta");
        if (request.Review == null || request.Review.RegisterId != cashRegister.Id)
            throw new InvalidOperationException("El arqueo no corresponde a la caja abierta.");
        if (_storage.CashCounts.Any(c => c.CashRegisterId == cashRegister.Id))
            throw new InvalidOperationException("La caja ya tiene un arqueo registrado.");

        var current = BuildReview(cashRegister);
        if (current != request.Review)
            throw new CashCountReviewOutdatedException(current);

        var expected = current.ExpectedAmount;
        var preview = PreviewCount(request.Lines, expected);
        var reason = request.Reason?.Trim();
        if (preview.Difference != 0m && string.IsNullOrWhiteSpace(reason))
            throw new InvalidOperationException("Debe indicar un motivo para la diferencia.");
        if (preview.CountedAmount == 0m && !request.ZeroCountConfirmed)
            throw new InvalidOperationException("Debe confirmar que el conteo de caja es cero.");
        if (!request.Confirmed)
            throw new InvalidOperationException("Debe confirmar el arqueo antes de cerrar la caja.");

        // Only what this session sold: other points and earlier sessions have their own closing summary.
        var sessionSales = _storage.Sales
            .Where(s => s != null && s.CashRegisterId == cashRegister.Id && s.Status == SaleStatus.Completed).ToList();
        var topProduct = SaleService.TopProductOf(sessionSales);

        var now = BusinessClock.Now;
        cashRegister.FinalAmount = preview.CountedAmount;
        cashRegister.ExpectedAmount = expected;
        cashRegister.IsOpen = false;
        cashRegister.CloseDate = now;
        _storage.CashCounts.Add(new CashCount
        {
            CashRegisterId = cashRegister.Id, CountedAt = now, UserId = user.Id, Username = user.Username,
            Lines = preview.Lines.Select(l => l.Clone()).ToList(), ExpectedAmount = expected,
            CountedAmount = preview.CountedAmount, Difference = preview.Difference,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason,
            ClientOperationId = request.ClientOperationId
        });

        var summary = new DailySummary
        {
            Date = _saleService.CurrentBusinessDay,
            TotalSales = sessionSales.Sum(s => s.Total),
            SalesCount = sessionSales.Count,
            TopProduct = topProduct.Name,
            TopProductQuantity = topProduct.Quantity,
            InitialCash = cashRegister.InitialAmount,
            FinalCash = cashRegister.FinalAmount,
            Difference = cashRegister.Difference,
            CashRegisterId = cashRegister.Id
        };

        _storage.Summaries.Add(summary);
        _storage.SaveToFile();
        return summary;
    }
}
