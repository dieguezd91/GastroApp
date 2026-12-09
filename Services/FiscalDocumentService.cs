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
        => _storage.FiscalDocuments
            .Where(d => d != null && d.SaleId == saleId)
            .OrderByDescending(d => d.CreatedAtUtc)
            .ThenByDescending(d => d.Id)
            .ToList();

    public FiscalDocument? GetLatestForSale(
        int saleId,
        FiscalDocumentKind kind = FiscalDocumentKind.Invoice,
        int? saleRefundId = null)
        => _storage.FiscalDocuments
            .Where(d => d != null &&
                        d.SaleId == saleId &&
                        d.DocumentKind == kind &&
                        (!saleRefundId.HasValue || d.SaleRefundId == saleRefundId.Value))
            .OrderByDescending(d => d.Status == FiscalDocumentStatus.Authorized)
            .ThenByDescending(d => d.CreatedAtUtc)
            .ThenByDescending(d => d.Id)
            .FirstOrDefault();

    public IReadOnlyList<FiscalDocument> GetPendingDocuments(User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        RequireLiveActorWithAny(actor, Permission.ManageFiscalSettings, Permission.ViewSalesHistory, Permission.SellPos);
        return _storage.FiscalDocuments
            .Where(d => d != null && d.Status is FiscalDocumentStatus.Pending or FiscalDocumentStatus.Contingency)
            .OrderBy(d => d.CreatedAtUtc)
            .ToList();
    }

    public ReceiptPrintRecord RecordSaleReceiptPrint(int saleId, User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        var live = RequireLiveActorWithAny(actor, Permission.SellPos, Permission.ViewSalesHistory, Permission.ManageFiscalSettings);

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
        var live = RequireLiveActorWithAny(actor, Permission.SellPos, Permission.ViewSalesHistory, Permission.ManageFiscalSettings);

        var sale = _storage.Sales.FirstOrDefault(s => s != null && s.Id == saleId)
            ?? throw new InvalidOperationException("La venta no existe.");
        if (sale.Status == SaleStatus.Cancelled)
            throw new InvalidOperationException("No podés facturar una venta anulada.");

        var existingAuthorized = _storage.FiscalDocuments.FirstOrDefault(d =>
            d != null && d.SaleId == saleId && d.DocumentKind == FiscalDocumentKind.Invoice && d.Status == FiscalDocumentStatus.Authorized);
        if (existingAuthorized != null)
        {
            return existingAuthorized;
        }

        var (taxCondition, emitterCuit, op) = RequireConfiguredArcaEmitter();
        var voucherType = ArcaProtocol.ResolveVoucherType(taxCondition, FiscalDocumentKind.Invoice, customer);
        var (netAmount, vatAmount) = SumLines(ArcaProtocol.BreakdownForSale(sale, voucherType), sale.Total);
        var (docType, docNum, custName) = NormalizeCustomer(customer);

        var doc = _storage.FiscalDocuments.FirstOrDefault(d =>
            d != null && d.SaleId == saleId && d.DocumentKind == FiscalDocumentKind.Invoice &&
            d.Status is FiscalDocumentStatus.Pending or FiscalDocumentStatus.Contingency or FiscalDocumentStatus.Rejected);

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
            doc.NetAmount = netAmount;
            doc.VatAmount = vatAmount;
            doc.TotalAmount = Math.Round(sale.Total, 2, MidpointRounding.AwayFromZero);
        }

        if (emitNow)
        {
            await TryAuthorizeDocumentAsync(doc, emitterCuit, op.ArcaEnvironment, associatedInvoice: null, cancellationToken).ConfigureAwait(false);
        }

        _storage.SaveToFile();
        return doc;
    }

    public async Task<FiscalDocument> QueueOrEmitCreditNoteAsync(
        int saleId,
        int? saleRefundId,
        User? actor,
        bool emitNow = true,
        CancellationToken cancellationToken = default)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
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
            return existingAuthorizedNc;
        }

        var (taxCondition, emitterCuit, op) = RequireConfiguredArcaEmitter();
        var customer = new CustomerFiscalInfo(baseInvoice.CustomerDocType, baseInvoice.CustomerDocNumber, baseInvoice.CustomerName);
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

        if (emitNow)
        {
            await TryAuthorizeDocumentAsync(doc, emitterCuit, op.ArcaEnvironment, baseInvoice, cancellationToken).ConfigureAwait(false);
        }

        _storage.SaveToFile();
        return doc;
    }

    public async Task<int> RetryPendingDocumentsAsync(User? actor, CancellationToken cancellationToken = default)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.PosAndCash);
        RequireLiveActorWithAny(actor, Permission.ManageFiscalSettings, Permission.ViewSalesHistory, Permission.SellPos);

        var (_, emitterCuit, op) = RequireConfiguredArcaEmitter();
        var pending = _storage.FiscalDocuments
            .Where(d => d != null && d.Status is FiscalDocumentStatus.Pending or FiscalDocumentStatus.Contingency)
            .OrderBy(d => d.CreatedAtUtc)
            .ToList();

        var authorizedCount = 0;
        foreach (var doc in pending)
        {
            FiscalDocument? assoc = null;
            if (doc.DocumentKind == FiscalDocumentKind.CreditNote)
            {
                assoc = _storage.FiscalDocuments.FirstOrDefault(d =>
                    d != null && d.SaleId == doc.SaleId && d.DocumentKind == FiscalDocumentKind.Invoice && d.Status == FiscalDocumentStatus.Authorized);
            }

            await TryAuthorizeDocumentAsync(doc, emitterCuit, op.ArcaEnvironment, assoc, cancellationToken).ConfigureAwait(false);
            if (doc.Status == FiscalDocumentStatus.Authorized)
            {
                authorizedCount++;
            }
        }

        if (pending.Count > 0)
        {
            _storage.SaveToFile();
        }
        return authorizedCount;
    }

    private async Task TryAuthorizeDocumentAsync(
        FiscalDocument doc,
        string emitterCuit,
        ArcaEnvironment environment,
        FiscalDocument? associatedInvoice,
        CancellationToken cancellationToken)
    {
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
            var simExp = DateTime.UtcNow.Date.AddDays(10);
            var qr = ArcaProtocol.BuildArcaQrUrl(
                emitterCuit,
                doc.PointOfSale,
                doc.VoucherType,
                nextVoucher,
                doc.CreatedAtUtc,
                doc.TotalAmount,
                doc.CustomerDocType,
                doc.CustomerDocNumber,
                simCae);
            doc.Status = FiscalDocumentStatus.Authorized;
            doc.VoucherNumber = nextVoucher;
            doc.Cae = simCae;
            doc.CaeExpiresAt = simExp;
            doc.ArcaQrUrl = qr;
            doc.AuthorizedAtUtc = DateTime.UtcNow;
            doc.ErrorMessage = null;
            return;
        }

        if (_arcaClient == null)
        {
            doc.Status = FiscalDocumentStatus.Pending;
            doc.ErrorMessage = "Cliente ARCA no configurado; comprobante en cola pendiente.";
            return;
        }

        var outcome = await _arcaClient.AuthorizeAsync(
            new ArcaAuthorizationRequest(
                emitterCuit,
                doc.PointOfSale,
                doc.VoucherType,
                environment,
                doc.CreatedAtUtc,
                doc.CustomerDocType,
                doc.CustomerDocNumber,
                doc.NetAmount,
                doc.VatAmount,
                doc.TotalAmount,
                associatedInvoice?.VoucherType,
                associatedInvoice?.PointOfSale,
                associatedInvoice?.VoucherNumber,
                vatLines),
            cancellationToken).ConfigureAwait(false);

        switch (outcome.Kind)
        {
            case ArcaAuthorizationResultKind.Authorized:
                doc.Status = FiscalDocumentStatus.Authorized;
                doc.VoucherNumber = outcome.VoucherNumber;
                doc.Cae = outcome.Cae;
                doc.CaeExpiresAt = outcome.CaeExpiresAt;
                doc.ArcaQrUrl = outcome.ArcaQrUrl;
                doc.AuthorizedAtUtc = DateTime.UtcNow;
                doc.ErrorMessage = null;
                break;
            case ArcaAuthorizationResultKind.Rejected:
                doc.Status = FiscalDocumentStatus.Rejected;
                doc.ErrorMessage = outcome.ErrorMessage;
                break;
            default:
                doc.Status = FiscalDocumentStatus.Pending;
                doc.ErrorMessage = outcome.ErrorMessage;
                break;
        }
    }

    /// <summary>Per-rate IVA of a document from its sale or refund lines; null when the source is gone (legacy totals are kept).</summary>
    public IReadOnlyList<FiscalVatLine>? VatLinesFor(FiscalDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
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
