namespace GastroApp.Models;

public enum SalesChannel
{
    Counter = 0,
    Salon = 1,
    Pickup = 2,
    Delivery = 3,
    DeliveryApp = 4
}

public enum PrinterPaperWidth
{
    Thermal58mm = 58,
    Thermal80mm = 80,
    A4 = 210
}

public enum ArcaEnvironment
{
    Homologation = 0,
    Production = 1
}

public sealed class PaymentMethodFeeRule
{
    public PaymentMethod PaymentMethod { get; set; }
    public decimal PercentageFee { get; set; }
    public decimal FixedFee { get; set; }
}

public sealed class SalesChannelFeeRule
{
    public SalesChannel Channel { get; set; }
    public string Label { get; set; } = string.Empty;
    public decimal PercentageFee { get; set; }
    public decimal FixedFee { get; set; }
}

/// <summary>Operational configuration of the business: commercial info, active modalities, payment methods, fees, and cash/discount policies (M01+M21).</summary>
public sealed class BusinessOperationalSettings
{
    public string CommercialName { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;

    public bool EnableCounter { get; set; } = true;
    public bool EnableSalon { get; set; }
    public bool EnablePickupDelivery { get; set; }
    public bool EnableProduction { get; set; }

    public List<PaymentMethod> EnabledPaymentMethods { get; set; } =
        Enum.GetValues<PaymentMethod>().ToList();

    public List<PaymentMethodFeeRule> PaymentMethodFees { get; set; } = new();
    public List<SalesChannelFeeRule> ChannelFees { get; set; } = new();

    public bool RequireSupervisorPinForDiscounts { get; set; }
    public decimal MaxCashierDiscountPercent { get; set; }
    public decimal DefaultOpeningCash { get; set; }

    public const int MaxCashPoints = 20;
    public const int MaxCashPointNameLength = 40;

    /// <summary>Places that charge at the same time, each with its own cash session (for example, main and bar).</summary>
    public List<string> CashPoints { get; set; } = [CashRegister.DefaultPointName];

    public const int MaxPreparationAreas = 10;
    public const int MaxPreparationAreaNameLength = 40;

    /// <summary>Places that prepare orders, each with its own list on the kitchen screen. The first one is the default.</summary>
    public List<string> PreparationAreas { get; set; } = ["Cocina"];

    /// <summary>Sales of the point of sale are also prepared from the kitchen screen, with an order number.</summary>
    public bool SendSalesToKitchen { get; set; }

    /// <summary>Tables of the dining room, grouped as the waiters see them. Empty when the business does not use tables.</summary>
    public List<DiningSector> DiningSectors { get; set; } = new();

    /// <summary>Empty when the business does not charge for delivering.</summary>
    public List<DeliveryZone> DeliveryZones { get; set; } = new();

    public const int MaxCouriers = 50;

    /// <summary>Who takes the deliveries. They do not need a user.</summary>
    public List<string> Couriers { get; set; } = new();

    /// <summary>Null when the category is served without preparation.</summary>
    public string? AreaFor(ProductCategory? category) => category?.SkipsPreparation == true
        ? null
        : PreparationAreas.FirstOrDefault(a => string.Equals(a, category?.PreparationArea, StringComparison.OrdinalIgnoreCase))
            ?? PreparationAreas.FirstOrDefault() ?? "Cocina";

    public static bool SameCashPoint(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public const int MaxBusinessDayStartHour = 12;

    /// <summary>Hour at which the business day starts: what is sold before it belongs to the previous day.</summary>
    public int BusinessDayStartHour { get; set; }

    public const int MaxLateOrderMinutes = 240;

    /// <summary>An order without a promised time that takes longer is late.</summary>
    public int LateOrderMinutes { get; set; } = 30;

    public DateTime BusinessDayOf(DateTime moment) => moment.AddHours(-BusinessDayStartHour).Date;

    public PrinterPaperWidth PaperWidth { get; set; } = PrinterPaperWidth.Thermal80mm;
    public string ReceiptFooterNote { get; set; } = string.Empty;
    public string ArcaEmitterCuit { get; set; } = string.Empty;
    public int ArcaPointOfSale { get; set; } = 1;
    public ArcaEnvironment ArcaEnvironment { get; set; } = ArcaEnvironment.Homologation;
    public bool ArcaAutoQueueOnSale { get; set; }

    public BusinessOperationalSettings Clone() => new()
    {
        CommercialName = CommercialName ?? string.Empty,
        Address = Address ?? string.Empty,
        Phone = Phone ?? string.Empty,
        EnableCounter = EnableCounter,
        EnableSalon = EnableSalon,
        EnablePickupDelivery = EnablePickupDelivery,
        EnableProduction = EnableProduction,
        EnabledPaymentMethods = (EnabledPaymentMethods ?? new List<PaymentMethod>()).Distinct().ToList(),
        PaymentMethodFees = (PaymentMethodFees ?? new List<PaymentMethodFeeRule>())
            .Select(f => new PaymentMethodFeeRule
            {
                PaymentMethod = f.PaymentMethod,
                PercentageFee = f.PercentageFee,
                FixedFee = f.FixedFee
            })
            .ToList(),
        ChannelFees = (ChannelFees ?? new List<SalesChannelFeeRule>())
            .Select(c => new SalesChannelFeeRule
            {
                Channel = c.Channel,
                Label = c.Label ?? string.Empty,
                PercentageFee = c.PercentageFee,
                FixedFee = c.FixedFee
            })
            .ToList(),
        RequireSupervisorPinForDiscounts = RequireSupervisorPinForDiscounts,
        MaxCashierDiscountPercent = MaxCashierDiscountPercent,
        DefaultOpeningCash = DefaultOpeningCash,
        BusinessDayStartHour = BusinessDayStartHour,
        LateOrderMinutes = LateOrderMinutes,
        CashPoints = (CashPoints ?? []).ToList(),
        PreparationAreas = (PreparationAreas ?? []).ToList(),
        SendSalesToKitchen = SendSalesToKitchen,
        DiningSectors = (DiningSectors ?? []).Select(s => new DiningSector { Name = s.Name ?? string.Empty, Tables = (s.Tables ?? []).ToList() }).ToList(),
        DeliveryZones = (DeliveryZones ?? []).Select(z => new DeliveryZone { Name = z.Name ?? string.Empty, Fee = z.Fee }).ToList(),
        Couriers = (Couriers ?? []).ToList(),
        PaperWidth = PaperWidth,
        ReceiptFooterNote = ReceiptFooterNote ?? string.Empty,
        ArcaEmitterCuit = ArcaEmitterCuit ?? string.Empty,
        ArcaPointOfSale = ArcaPointOfSale,
        ArcaEnvironment = ArcaEnvironment,
        ArcaAutoQueueOnSale = ArcaAutoQueueOnSale
    };
}

public sealed record SetupChecklistItem(
    string Key,
    string Label,
    bool Completed,
    string ActionRoute,
    string ActionLabel);

public sealed record BusinessSetupChecklist(
    IReadOnlyList<SetupChecklistItem> Items,
    int CompletedCount,
    int TotalCount);
