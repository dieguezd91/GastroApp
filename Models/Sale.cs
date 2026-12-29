using System.Text.Json.Serialization;

namespace GastroApp.Models;

public enum DiscountType
{
    None = 0,
    Percentage = 1,
    Fixed = 2
}

public enum PaymentMethod
{
    Cash = 0,
    DebitCard = 1,
    CreditCard = 2,
    Transfer = 3,
    MercadoPago = 4,
    Other = 5
}

public class SalePayment
{
    [JsonIgnore]
    public int Id { get; set; }

    [JsonIgnore]
    public int SaleId { get; set; }

    public PaymentMethod PaymentMethod { get; set; }
    // Importe aplicado a la venta; el efectivo entregado puede ser mayor.
    public decimal Amount { get; set; }
    public decimal? ReceivedAmount { get; set; }
    /// <summary>Charged on top of the amount. Never in cash: that tip does not go through the register.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public decimal TipAmount { get; set; }
    // Los pagos históricos o inválidos nunca muestran un vuelto ficticio.
    public decimal Change => PaymentMethod == PaymentMethod.Cash && Amount > 0m
        && ReceivedAmount >= Amount ? ReceivedAmount.Value - Amount : 0m;
}

public class Sale : IBranchScoped
{
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; } = 1;

    [JsonIgnore]
    public int BranchId { get; set; } = 1;

    /// <summary>The account it charges. Its stock was already discounted when the orders were sent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int? AccountId { get; set; }

    /// <summary>Where it was sold. The one of the account when it charges one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public SalesChannel Channel { get; set; }

    // Historical sales without a register link remain unlinked.
    public int? CashRegisterId { get; set; }
    public DateTime Date { get; set; } = BusinessClock.Now;
    // Operator who registered the sale; historical sales keep null ("Sin registro").
    public int? CreatedByUserId { get; set; }
    public string? CreatedByUsername { get; set; }
    public List<SaleItem> Items { get; set; } = new();
    // Las ventas históricas sin Payments conservan una colección vacía.
    public List<SalePayment> Payments { get; set; } = new();
    // Missing historical fields default to Completed and an unreliable snapshot.
    public SaleStatus Status { get; set; } = SaleStatus.Completed;
    public string? CancellationReason { get; set; }
    public DateTime? CancelledAt { get; set; }
    public int? CancelledByUserId { get; set; }
    public string? CancelledByUsername { get; set; }
    public bool IsStockConsumptionReliable { get; set; }
    public List<SaleStockConsumption>? StockConsumption { get; set; } = new();

    public DiscountType DiscountType { get; set; } = DiscountType.None;
    public decimal DiscountValue { get; set; } = 0m;
    public int? DiscountAuthorizedByUserId { get; set; }
    public string? DiscountAuthorizedByUsername { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid? ClientOperationId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RecordedOffline { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime? ClientRecordedAt { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ReceiptPrintCount { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime? LastReceiptPrintedAtUtc { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? LastReceiptPrintedByUsername { get; set; }

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }

    [JsonIgnore]
    public CashRegister? CashRegister { get; set; }

    // El descuento de la venta se aplica después de los descuentos de línea.
    public decimal Subtotal => Items?.Sum(i => i?.Subtotal ?? 0m) ?? 0m;
    public decimal DiscountAmount => DiscountCalculation.Calculate(Subtotal, DiscountType, DiscountValue);
    public decimal Total => Math.Max(0m, Subtotal - DiscountAmount);
}

public class SaleItem
{
    [JsonIgnore]
    public int Id { get; set; }

    [JsonIgnore]
    public int SaleId { get; set; }

    [JsonIgnore]
    public int LineIndex { get; set; }

    [JsonIgnore]
    public bool HasStockConsumptionSnapshot { get; set; }

    /// <summary>The order line it charges, when the sale comes from an account.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int? OrderLineId { get; set; }

    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public int Quantity { get; set; }
    public string? Notes { get; set; }
    public string? SelectedOptionsSummary { get; set; }
    // Ingredients consumed by this line at checkout (stock units). Null on legacy lines, which cannot be restocked.
    public List<SaleStockConsumption>? StockConsumption { get; set; }

    public DiscountType DiscountType { get; set; } = DiscountType.None;
    public decimal DiscountValue { get; set; } = 0m;

    // Product's IVA rate captured at checkout so later product edits never change an issued voucher.
    // Null on lines stored before rates existed; they count as the general rate.
    public decimal? VatRate { get; set; }

    /// <summary>What a unit cost when it was sold. Null when it was unknown, and on lines older than this record.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public decimal? UnitCost { get; set; }

    [JsonIgnore]
    public decimal EffectiveVatRate => VatRate ?? FiscalRules.DefaultSalesVatRate;

    public decimal GrossSubtotal => Math.Max(0m, Price * Quantity);
    // El descuento fijo corresponde a toda la línea, no a cada unidad.
    public decimal DiscountAmount => DiscountCalculation.Calculate(GrossSubtotal, DiscountType, DiscountValue);
    public decimal Subtotal => Math.Max(0m, GrossSubtotal - DiscountAmount);
}

internal static class DiscountCalculation
{
    public static decimal Calculate(decimal applicableBase, DiscountType type, decimal value)
    {
        // Proteger importes derivados de datos inválidos; el servicio rechaza esos descuentos.
        // Porcentaje: base * valor / 100 con decimal, sin nuevo redondeo monetario.
        return type switch
        {
            DiscountType.Percentage => applicableBase * Math.Clamp(value, 0m, 100m) / 100m,
            DiscountType.Fixed => Math.Clamp(value, 0m, applicableBase),
            _ => 0m
        };
    }
}
