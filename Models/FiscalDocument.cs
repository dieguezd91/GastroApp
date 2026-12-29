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

/// <summary>ARCA codes of the customer's IVA condition, required in every voucher (RG 5616).</summary>
public enum CustomerVatCondition
{
    ResponsableInscripto = 1,
    Exento = 4,
    ConsumidorFinal = 5,
    Monotributo = 6
}

/// <summary>Without a condition, a customer with CUIT is Responsable Inscripto and any other is Consumidor Final.</summary>
public sealed record CustomerFiscalInfo(int DocType = 99, string? DocNumber = null, string? Name = null, CustomerVatCondition? VatCondition = null);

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
    /// <summary>
    /// The number of an attempt that ARCA did not answer. It may have authorized it, so the next attempt asks for that
    /// number before taking another one. Null once ARCA answered.
    /// </summary>
    public long? SentVoucherNumber { get; set; }
    /// <summary>The date ARCA has for the voucher; it is of the day it was sent, not of the sale.</summary>
    public DateOnly? IssuedOn { get; set; }
    public FiscalDocumentStatus Status { get; set; } = FiscalDocumentStatus.Pending;

    public int CustomerDocType { get; set; } = 99;
    public string CustomerDocNumber { get; set; } = "0";
    public string CustomerName { get; set; } = "Consumidor Final";
    public CustomerVatCondition CustomerVatCondition { get; set; } = CustomerVatCondition.ConsumidorFinal;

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
