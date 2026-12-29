using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

/// <summary>
/// Owns receipt print/reprint tracking and ARCA electronic document queuing/emission (P8, P9, M13).
/// Electronic invoicing never blocks or duplicates POS payments when deferred or offline.
/// </summary>
public class FiscalDocumentService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private readonly IArcaClient? _arcaClient;
    private readonly AuthService? _authService;
    private readonly DemoModeService? _demoMode;
    private DataStorageService _storage => _getStorage();

    public FiscalDocumentService(DataStorageService storage, IArcaClient? arcaClient = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
        _arcaClient = arcaClient;
    }

    [ActivatorUtilitiesConstructor]
    public FiscalDocumentService(
        ITenantStorageAccessor storageAccessor,
        IArcaClient? arcaClient = null,
        AuthService? authService = null,
        DemoModeService? demoMode = null)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
        _arcaClient = arcaClient;
        _authService = authService;
        _demoMode = demoMode;
    }

    public IReadOnlyList<FiscalDocument> GetForSale(int saleId)
    {
        using var workspace = _storage.EnterScope();
        return _storage.FiscalDocuments
            .Where(d => d != null && d.SaleId == saleId)
            .OrderByDescending(d => d.CreatedAtUtc)
            .ThenByDescending(d => d.Id)
            .ToList();
    }

    public FiscalDocument? GetLatestForSale(
        int saleId,
        FiscalDocumentKind kind = FiscalDocumentKind.Invoice,
        int? saleRefundId = null)
    {
        using var workspace = _storage.EnterScope();
        return _storage.FiscalDocuments
            .Where(d => d != null &&
                        d.SaleId == saleId &&
                        d.DocumentKind == kind &&
                        (!saleRefundId.HasValue || d.SaleRefundId == saleRefundId.Value))
            .OrderByDescending(d => d.Status == FiscalDocumentStatus.Authorized)
            .ThenByDescending(d => d.CreatedAtUtc)
            .ThenByDescending(d => d.Id)
            .FirstOrDefault();
    }

    public IReadOnlyList<FiscalDocument> GetPendingDocuments(User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        RequireLiveActorWithAny(actor, Permission.ManageFiscalSettings, Permission.ViewSalesHistory, Permission.SellPos);
        using var workspace = _storage.EnterScope();
        return PendingDocuments();
    }

    public ReceiptPrintRecord RecordSaleReceiptPrint(int saleId, User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        var live = RequireLiveActorWithAny(actor, Permission.SellPos, Permission.ViewSalesHistory, Permission.ManageFiscalSettings);
        using var workspace = _storage.EnterScope();

        var sale = _storage.Sales.FirstOrDefault(s => s != null && s.Id == saleId)
            ?? throw new InvalidOperationException("La venta no existe.");

        var nextCount = checked(sale.ReceiptPrintCount + 1);
        var printedAt = DateTime.UtcNow;
        sale.ReceiptPrintCount = nextCount;
        sale.LastReceiptPrintedAtUtc = printedAt;
        sale.LastReceiptPrintedByUsername = live?.Username;
        _storage.SaveToFile();

        return new ReceiptPrintRecord(nextCount, nextCount > 1, printedAt, live?.Username);
    }

    public async Task<FiscalDocument> QueueOrEmitForSaleAsync(
        int saleId,
        CustomerFiscalInfo? customer,
        User? actor,
        bool emitNow = true,
        CancellationToken cancellationToken = default)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        return await QueueOrEmitAsync(() => PrepareInvoice(saleId, customer, actor), emitNow, cancellationToken).ConfigureAwait(false);
    }

    // Sends one document at a time: a second terminal asking for the same sale waits here and then finds the document
    // already authorized. Queuing does not wait, so a slow ARCA never holds the checkout.
    private async Task<FiscalDocument> QueueOrEmitAsync(Func<PreparedDocument> prepare, bool emitNow, CancellationToken cancellationToken)
    {
        if (!emitNow)
            return StorePrepared(prepare).Document;

        var gate = _storage.FiscalEmissionGate;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var prepared = StorePrepared(prepare);
            if (prepared.Document.Status != FiscalDocumentStatus.Authorized)
                await TryAuthorizeDocumentAsync(prepared, cancellationToken).ConfigureAwait(false);
            return prepared.Document;
        }
        finally
        {
            gate.Release();
        }
    }

    // The pending document is stored before calling ARCA, so a failure in between cannot lose it.
    private PreparedDocument StorePrepared(Func<PreparedDocument> prepare)
    {
        using var workspace = _storage.EnterScope();
        var prepared = prepare();
        _storage.SaveToFile();
        return prepared;
    }

    private PreparedDocument PrepareInvoice(int saleId, CustomerFiscalInfo? customer, User? actor)
    {
        var live = RequireLiveActorWithAny(actor, Permission.SellPos, Permission.ViewSalesHistory, Permission.ManageFiscalSettings);

        var sale = _storage.Sales.FirstOrDefault(s => s != null && s.Id == saleId)
            ?? throw new InvalidOperationException("La venta no existe.");
        if (sale.Status == SaleStatus.Cancelled)
            throw new InvalidOperationException("No podés facturar una venta anulada.");

        var existingAuthorized = _storage.FiscalDocuments.FirstOrDefault(d =>
            d != null && d.SaleId == saleId && d.DocumentKind == FiscalDocumentKind.Invoice && d.Status == FiscalDocumentStatus.Authorized);
        if (existingAuthorized != null)
        {
            return new PreparedDocument(existingAuthorized);
        }

        var (taxCondition, emitterCuit, op) = RequireConfiguredArcaEmitter();
        var doc = _storage.FiscalDocuments.FirstOrDefault(d =>
            d != null && d.SaleId == saleId && d.DocumentKind == FiscalDocumentKind.Invoice &&
            d.Status is FiscalDocumentStatus.Pending or FiscalDocumentStatus.Contingency or FiscalDocumentStatus.Rejected);
        // ARCA may have it already, so it cannot change until that is known.
        if (doc?.SentVoucherNumber != null) return new PreparedDocument(doc, emitterCuit, op.ArcaEnvironment);

        // Sending it again without a customer keeps the one it had.
        if (customer == null && doc != null) customer = CustomerOf(doc);
        var (docType, docNum, custName) = NormalizeCustomer(customer);
        var vatCondition = ArcaProtocol.VatConditionOf(new CustomerFiscalInfo(docType, docNum, custName, customer?.VatCondition));
        var voucherType = ArcaProtocol.ResolveVoucherType(taxCondition, FiscalDocumentKind.Invoice, new CustomerFiscalInfo(docType, docNum, custName, vatCondition));
        var (netAmount, vatAmount) = SumLines(ArcaProtocol.BreakdownForSale(sale, voucherType), sale.Total);

        if (doc == null)
        {
            doc = new FiscalDocument
            {
                Id = _storage.GetNextFiscalDocumentId(),
                SaleId = saleId,
                DocumentKind = FiscalDocumentKind.Invoice,
                VoucherType = voucherType,
                PointOfSale = op.ArcaPointOfSale,
                Status = FiscalDocumentStatus.Pending,
                CustomerDocType = docType,
                CustomerDocNumber = docNum,
                CustomerName = custName,
                CustomerVatCondition = vatCondition,
                NetAmount = netAmount,
                VatAmount = vatAmount,
                TotalAmount = Math.Round(sale.Total, 2, MidpointRounding.AwayFromZero),
                RequestedByUserId = live?.Id,
                RequestedByUsername = live?.Username,
                CreatedAtUtc = DateTime.UtcNow,
                ClientOperationId = Guid.NewGuid()
            };
            _storage.FiscalDocuments.Add(doc);
        }
        else
        {
            doc.VoucherType = voucherType;
            doc.PointOfSale = op.ArcaPointOfSale;
            doc.CustomerDocType = docType;
            doc.CustomerDocNumber = docNum;
            doc.CustomerName = custName;
            doc.CustomerVatCondition = vatCondition;
            doc.NetAmount = netAmount;
            doc.VatAmount = vatAmount;
            doc.TotalAmount = Math.Round(sale.Total, 2, MidpointRounding.AwayFromZero);
        }

        return new PreparedDocument(doc, emitterCuit, op.ArcaEnvironment);
    }

    public async Task<FiscalDocument> QueueOrEmitCreditNoteAsync(
        int saleId,
        int? saleRefundId,
        User? actor,
        bool emitNow = true,
        CancellationToken cancellationToken = default)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        return await QueueOrEmitAsync(() => PrepareCreditNote(saleId, saleRefundId, actor), emitNow, cancellationToken).ConfigureAwait(false);
    }

    private PreparedDocument PrepareCreditNote(int saleId, int? saleRefundId, User? actor)
    {
        var live = RequireLiveActorWithAny(actor, Permission.CancelOrRefundSale, Permission.ManageFiscalSettings);

        var sale = _storage.Sales.FirstOrDefault(s => s != null && s.Id == saleId)
            ?? throw new InvalidOperationException("La venta no existe.");

        var baseInvoice = _storage.FiscalDocuments.FirstOrDefault(d =>
            d != null && d.SaleId == saleId && d.DocumentKind == FiscalDocumentKind.Invoice && d.Status == FiscalDocumentStatus.Authorized)
            ?? throw new InvalidOperationException("La venta no tiene un comprobante fiscal autorizado para emitir una Nota de Crédito.");

        decimal targetTotal;
        SaleRefund? refund = null;
        if (saleRefundId.HasValue)
        {
            refund = _storage.SaleRefunds.FirstOrDefault(r => r != null && r.Id == saleRefundId.Value && r.SaleId == saleId)
                ?? throw new InvalidOperationException("La devolución indicada no existe para esta venta.");
            targetTotal = refund.Total;
        }
        else
        {
            if (sale.Status != SaleStatus.Cancelled)
                throw new InvalidOperationException("Solo podés emitir Nota de Crédito por anulación sobre una venta anulada.");
            targetTotal = sale.Total;
        }

        var existingAuthorizedNc = _storage.FiscalDocuments.FirstOrDefault(d =>
            d != null && d.SaleId == saleId && d.DocumentKind == FiscalDocumentKind.CreditNote &&
            d.SaleRefundId == saleRefundId && d.Status == FiscalDocumentStatus.Authorized);
        if (existingAuthorizedNc != null)
        {
            return new PreparedDocument(existingAuthorizedNc);
        }

        var (taxCondition, emitterCuit, op) = RequireConfiguredArcaEmitter();
        var customer = CustomerOf(baseInvoice);
        var voucherType = ArcaProtocol.ResolveVoucherType(taxCondition, FiscalDocumentKind.CreditNote, customer);
        var (netAmount, vatAmount) = SumLines(
            refund != null ? ArcaProtocol.BreakdownForRefund(sale, refund, voucherType) : ArcaProtocol.BreakdownForSale(sale, voucherType),
            targetTotal);

        var doc = _storage.FiscalDocuments.FirstOrDefault(d =>
            d != null && d.SaleId == saleId && d.DocumentKind == FiscalDocumentKind.CreditNote &&
            d.SaleRefundId == saleRefundId &&
            d.Status is FiscalDocumentStatus.Pending or FiscalDocumentStatus.Contingency or FiscalDocumentStatus.Rejected);

        if (doc == null)
        {
            doc = new FiscalDocument
            {
                Id = _storage.GetNextFiscalDocumentId(),
                SaleId = saleId,
                SaleRefundId = saleRefundId,
                DocumentKind = FiscalDocumentKind.CreditNote,
                VoucherType = voucherType,
                PointOfSale = op.ArcaPointOfSale,
                Status = FiscalDocumentStatus.Pending,
                CustomerDocType = baseInvoice.CustomerDocType,
                CustomerDocNumber = baseInvoice.CustomerDocNumber,
                CustomerName = baseInvoice.CustomerName,
                CustomerVatCondition = baseInvoice.CustomerVatCondition,
                NetAmount = netAmount,
                VatAmount = vatAmount,
                TotalAmount = Math.Round(targetTotal, 2, MidpointRounding.AwayFromZero),
                RequestedByUserId = live?.Id,
                RequestedByUsername = live?.Username,
                CreatedAtUtc = DateTime.UtcNow,
                ClientOperationId = Guid.NewGuid()
            };
            _storage.FiscalDocuments.Add(doc);
        }

        return new PreparedDocument(doc, emitterCuit, op.ArcaEnvironment, baseInvoice);
    }

    public async Task<int> RetryPendingDocumentsAsync(User? actor, CancellationToken cancellationToken = default)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        RequireLiveActorWithAny(actor, Permission.ManageFiscalSettings, Permission.ViewSalesHistory, Permission.SellPos);

        List<FiscalDocument> pending;
        lock (_storage.SyncRoot)
        {
            RequireConfiguredArcaEmitter();
            pending = PendingDocuments();
        }

        var authorizedCount = 0;
        var gate = _storage.FiscalEmissionGate;
        foreach (var doc in pending)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                PreparedDocument prepared;
                lock (_storage.SyncRoot)
                {
                    // Another terminal may have sent it while this one waited.
                    if (!IsPending(doc) || !_storage.FiscalDocuments.Contains(doc)) continue;
                    prepared = PreparePending(doc);
                }

                await TryAuthorizeDocumentAsync(prepared, cancellationToken).ConfigureAwait(false);
                if (doc.Status == FiscalDocumentStatus.Authorized) authorizedCount++;
            }
            finally
            {
                gate.Release();
            }
        }
        return authorizedCount;
    }

    private static bool IsPending(FiscalDocument doc) =>
        doc.Status is FiscalDocumentStatus.Pending or FiscalDocumentStatus.Contingency;

    private List<FiscalDocument> PendingDocuments() => _storage.FiscalDocuments
        .Where(d => d != null && IsPending(d))
        .OrderBy(d => d.CreatedAtUtc)
        .ToList();

    private PreparedDocument PreparePending(FiscalDocument doc)
    {
        var (_, emitterCuit, op) = RequireConfiguredArcaEmitter();
        var invoice = doc.DocumentKind != FiscalDocumentKind.CreditNote ? null
            : _storage.FiscalDocuments.FirstOrDefault(d =>
                d != null && d.SaleId == doc.SaleId && d.DocumentKind == FiscalDocumentKind.Invoice && d.Status == FiscalDocumentStatus.Authorized);
        return new PreparedDocument(doc, emitterCuit, op.ArcaEnvironment, invoice);
    }

    /// <summary>A document and what ARCA needs to authorize it, read under the workspace lock.</summary>
    private sealed record PreparedDocument(
        FiscalDocument Document,
        string EmitterCuit = "",
        ArcaEnvironment Environment = default,
        FiscalDocument? AssociatedInvoice = null);

    private async Task TryAuthorizeDocumentAsync(
        PreparedDocument prepared,
        CancellationToken cancellationToken)
    {
        // Kept across the call: if the session ends meanwhile, the answer still belongs to this workspace.
        var storage = _storage;
        ArcaAuthorizationRequest? request;
        lock (storage.SyncRoot)
        {
            request = BeginAttempt(prepared);
            if (request == null)
            {
                storage.SaveToFile();
                return;
            }
        }

        // Stored before sending: if the answer is lost, the next attempt asks for this number instead of taking another.
        void Sending(long number)
        {
            lock (storage.SyncRoot)
            {
                prepared.Document.SentVoucherNumber = number;
                storage.SaveToFile();
            }
        }

        var outcome = await _arcaClient!.AuthorizeAsync(request, Sending, cancellationToken).ConfigureAwait(false);

        lock (storage.SyncRoot)
        {
            ApplyOutcome(prepared.Document, outcome);
            storage.SaveToFile();
        }
    }

    // Records the attempt; null when it was resolved without calling ARCA (demo, or no client configured).
    private ArcaAuthorizationRequest? BeginAttempt(PreparedDocument prepared)
    {
        var (doc, emitterCuit, environment, associatedInvoice) = prepared;
        doc.AttemptsCount++;
        doc.LastAttemptAtUtc = DateTime.UtcNow;

        // Recomputed from the immutable sale/refund lines so a retry sends the same per-rate split it stored.
        var vatLines = VatLinesFor(doc);
        if (vatLines != null)
        {
            (doc.NetAmount, doc.VatAmount) = SumLines(vatLines, doc.TotalAmount);
        }

        if (_demoMode?.IsDemoBusiness(_authService?.CurrentBusiness) == true)
        {
            var nextVoucher = _storage.FiscalDocuments
                .Where(d => d?.VoucherNumber is > 0)
                .Select(d => d!.VoucherNumber!.Value)
                .DefaultIfEmpty(0)
                .Max() + 1;
            var simCae = $"79{nextVoucher:D12}";
            var simExp = BusinessClock.Today.AddDays(10);
            var qr = ArcaProtocol.BuildArcaQrUrl(
                emitterCuit,
                doc.PointOfSale,
                doc.VoucherType,
                nextVoucher,
                BusinessClock.Today,
                doc.TotalAmount,
                doc.CustomerDocType,
                doc.CustomerDocNumber,
                simCae);
            doc.Status = FiscalDocumentStatus.Authorized;
            doc.VoucherNumber = nextVoucher;
            doc.Cae = simCae;
            doc.CaeExpiresAt = simExp;
            doc.ArcaQrUrl = qr;
            doc.IssuedOn = DateOnly.FromDateTime(BusinessClock.Today);
            doc.AuthorizedAtUtc = DateTime.UtcNow;
            doc.ErrorMessage = null;
            return null;
        }

        if (_arcaClient == null)
        {
            doc.Status = FiscalDocumentStatus.Pending;
            doc.ErrorMessage = "Cliente ARCA no configurado; comprobante en cola pendiente.";
            return null;
        }

        var saleCancelled = doc.DocumentKind == FiscalDocumentKind.Invoice
            && _storage.Sales.FirstOrDefault(s => s != null && s.Id == doc.SaleId)?.Status == SaleStatus.Cancelled;
        // Another of our documents has that number, so ARCA never took this one.
        if (doc.SentVoucherNumber is { } sent && _storage.FiscalDocuments.Any(d => d != null && d.Id != doc.Id && d.VoucherNumber == sent
                && d.VoucherType == doc.VoucherType && d.PointOfSale == doc.PointOfSale))
            doc.SentVoucherNumber = null;
        if (saleCancelled && doc.SentVoucherNumber == null)
        {
            doc.Status = FiscalDocumentStatus.Rejected;
            doc.ErrorMessage = ArcaHttpClient.CancelledSaleMessage;
            return null;
        }

        return new ArcaAuthorizationRequest(
            emitterCuit,
            doc.PointOfSale,
            doc.VoucherType,
            environment,
            // ARCA takes neither an old date nor one earlier than its last voucher.
            BusinessClock.Today,
            doc.CustomerDocType,
            doc.CustomerDocNumber,
            doc.NetAmount,
            doc.VatAmount,
            doc.TotalAmount,
            associatedInvoice?.VoucherType,
            associatedInvoice?.PointOfSale,
            associatedInvoice?.VoucherNumber,
            vatLines,
            doc.CustomerVatCondition,
            doc.SentVoucherNumber,
            saleCancelled);
    }

    private static void ApplyOutcome(FiscalDocument doc, ArcaAuthorizationOutcome outcome)
    {
        if (outcome.Kind != ArcaAuthorizationResultKind.Deferred) doc.SentVoucherNumber = null;
        switch (outcome.Kind)
        {
            case ArcaAuthorizationResultKind.Authorized:
                doc.Status = FiscalDocumentStatus.Authorized;
                doc.VoucherNumber = outcome.VoucherNumber;
                doc.Cae = outcome.Cae;
                doc.CaeExpiresAt = outcome.CaeExpiresAt;
                doc.ArcaQrUrl = outcome.ArcaQrUrl;
                doc.IssuedOn = outcome.IssuedOn;
                doc.AuthorizedAtUtc = DateTime.UtcNow;
                doc.ErrorMessage = null;
                break;
            case ArcaAuthorizationResultKind.Rejected:
                doc.Status = FiscalDocumentStatus.Rejected;
                doc.ErrorMessage = Shorten(outcome.ErrorMessage);
                break;
            default:
                doc.Status = FiscalDocumentStatus.Pending;
                doc.ErrorMessage = Shorten(outcome.ErrorMessage);
                break;
        }
    }

    // ARCA can answer with several messages; the column has a limit.
    private static string? Shorten(string? message) => message?.Length > 500 ? message[..500] : message;

    private static CustomerFiscalInfo CustomerOf(FiscalDocument doc) =>
        new(doc.CustomerDocType, doc.CustomerDocNumber, doc.CustomerName, doc.CustomerVatCondition);

    /// <summary>Per-rate IVA of a document from its sale or refund lines; null when the source is gone (legacy totals are kept).</summary>
    public IReadOnlyList<FiscalVatLine>? VatLinesFor(FiscalDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        using var workspace = _storage.EnterScope();
        var sale = _storage.Sales.FirstOrDefault(s => s != null && s.Id == doc.SaleId);
        if (sale == null) return null;

        if (doc.DocumentKind == FiscalDocumentKind.CreditNote && doc.SaleRefundId.HasValue)
        {
            var refund = _storage.SaleRefunds.FirstOrDefault(r => r != null && r.Id == doc.SaleRefundId.Value && r.SaleId == doc.SaleId);
            return refund == null ? null : ArcaProtocol.BreakdownForRefund(sale, refund, doc.VoucherType);
        }
        return ArcaProtocol.BreakdownForSale(sale, doc.VoucherType);
    }

    // C vouchers have no lines: the whole total is the net amount.
    private static (decimal Net, decimal Vat) SumLines(IReadOnlyList<FiscalVatLine> lines, decimal total)
        => lines.Count == 0
            ? (Math.Round(Math.Max(0m, total), 2, MidpointRounding.AwayFromZero), 0m)
            : (lines.Sum(l => l.Net), lines.Sum(l => l.Vat));

    private (TaxCondition TaxCondition, string EmitterCuit, BusinessOperationalSettings Operational) RequireConfiguredArcaEmitter()
    {
        var taxCondition = _storage.BusinessSettings.TaxCondition
            ?? throw new InvalidOperationException("Configurá primero la condición frente al IVA del negocio en Datos fiscales.");

        var op = _storage.BusinessSettings.Operational ?? new BusinessOperationalSettings();
        if (!FiscalRules.TryNormalizeCuit(op.ArcaEmitterCuit, out var cuit))
            throw new InvalidOperationException("Configurá un CUIT emisor válido para ARCA en Configuración del negocio.");

        return (taxCondition, cuit, op);
    }

    private static (int DocType, string DocNumber, string Name) NormalizeCustomer(CustomerFiscalInfo? customer)
    {
        if (customer == null)
            return (99, "0", "Consumidor Final");

        var docNumber = (customer.DocNumber ?? string.Empty).Trim().Replace("-", string.Empty);
        if (string.IsNullOrWhiteSpace(docNumber) || docNumber == "0")
            return (99, "0", string.IsNullOrWhiteSpace(customer.Name) ? "Consumidor Final" : customer.Name.Trim());

        var docType = customer.DocType == 80 ? 80 : 96;
        if (docType == 80 && !FiscalRules.TryNormalizeCuit(docNumber, out docNumber))
            throw new InvalidOperationException("El CUIT del cliente no es válido.");

        var name = string.IsNullOrWhiteSpace(customer.Name) ? $"Doc. {docNumber}" : customer.Name.Trim();
        return (docType, docNumber, name);
    }

    private User RequireLiveActorWithAny(User? actor, params Permission[] permissions)
    {
        if (actor == null)
            throw new UnauthorizedAccessException("Tu sesión expiró o tu usuario no está vigente.");
        var live = _storage.FindLiveUser(actor)
            ?? throw new UnauthorizedAccessException("Tu sesión expiró o tu usuario no está vigente.");
        if (!permissions.Any(p => RolePermissions.HasPermission(live.Role, p)))
            throw new UnauthorizedAccessException("Tu rol no tiene permiso para operar con comprobantes fiscales.");
        return live;
    }
}
