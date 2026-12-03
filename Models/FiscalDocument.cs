using System.Text.Json.Serialization;

namespace GastroApp.Models;

public enum FiscalDocumentKind
{
    Invoice = 0,
    CreditNote = 1
}

/// <summary>AFIP/ARCA CbteTipo codes used by WSFEv1.</summary>
public enum FiscalVoucherType
{
    FacturaA = 1,
    NotaCreditoA = 3,
    FacturaB = 6,
    NotaCreditoB = 8,
    FacturaC = 11,
    NotaCreditoC = 13
}

public enum FiscalDocumentStatus
{
    Pending = 0,
    Authorized = 1,
    Rejected = 2,
    Contingency = 3
}

public sealed record CustomerFiscalInfo(int DocType = 99, string? DocNumber = null, string? Name = null);

/// <summary>IVA of one alícuota on an A/B voucher: Net is the taxable base and Vat the rounded tax, both in pesos.</summary>
public sealed record FiscalVatLine(decimal Rate, decimal Net, decimal Vat);

public sealed record ReceiptPrintRecord(int PrintNumber, bool IsCopy, DateTime PrintedAtUtc, string? PrintedByUsername);

/// <summary>Tenant/branch-scoped electronic fiscal document (ARCA WSFEv1 invoice or credit note).</summary>
public class FiscalDocument : IBranchScoped
{
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; } = 1;

    [JsonIgnore]
    public int BranchId { get; set; } = 1;

    public int SaleId { get; set; }
    public int? SaleRefundId { get; set; }

    public FiscalDocumentKind DocumentKind { get; set; } = FiscalDocumentKind.Invoice;
    public FiscalVoucherType VoucherType { get; set; } = FiscalVoucherType.FacturaC;
    public int PointOfSale { get; set; } = 1;
    public long? VoucherNumber { get; set; }
    public FiscalDocumentStatus Status { get; set; } = FiscalDocumentStatus.Pending;

    public int CustomerDocType { get; set; } = 99;
    public string CustomerDocNumber { get; set; } = "0";
    public string CustomerName { get; set; } = "Consumidor Final";

    public decimal NetAmount { get; set; }
    public decimal VatAmount { get; set; }
    public decimal TotalAmount { get; set; }

    public string? Cae { get; set; }
    public DateTime? CaeExpiresAt { get; set; }
    public string? ArcaQrUrl { get; set; }
    public string? ErrorMessage { get; set; }
    public int AttemptsCount { get; set; }

    public int? RequestedByUserId { get; set; }
    public string? RequestedByUsername { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? AuthorizedAtUtc { get; set; }
    public DateTime? LastAttemptAtUtc { get; set; }

    public Guid ClientOperationId { get; set; } = Guid.NewGuid();

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }

    [JsonIgnore]
    public Sale? Sale { get; set; }
}
