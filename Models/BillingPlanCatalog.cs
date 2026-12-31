namespace GastroApp.Models;

/// <summary>Commercial definition for a Mandil plan tier.</summary>
public sealed record BillingPlanDefinition(
    PlanTier Tier,
    string Code,
    string Name,
    string Tagline,
    string? Badge,
    decimal MonthlyPriceArs,
    decimal AnnualTotalArs,
    decimal AnnualMonthlyEquivalentArs,
    decimal AnnualSavingsArs,
    bool IsAvailableForCheckout,
    IReadOnlyList<string> Highlights);

/// <summary>Authoritative commercial catalog and billing cycle calculations for Mandil plans.</summary>
public static class BillingPlanCatalog
{
    private static readonly IReadOnlyList<BillingPlanDefinition> Plans =
    [
        new(
            PlanTier.Recetas,
            "recetas",
            "Recetas y Costos",
            "Ordená tus costos y márgenes antes de cambiar de caja.",
            "30 días gratis · 1.ª vez",
            MonthlyPriceArs: 6900m,
            AnnualTotalArs: 66000m,
            AnnualMonthlyEquivalentArs: 5500m,
            AnnualSavingsArs: 16800m,
            IsAvailableForCheckout: true,
            Highlights:
            [
                "Recetas y costos estandarizados por porción",
                "Ingredientes, stock, conteos y movimientos",
                "Proveedores y facturas con discriminación de IVA",
                "Catálogo de productos y alertas de margen"
            ]),
        new(
            PlanTier.Local,
            "local",
            "Local en Marcha",
            "Mostrador, stock automático, arqueo de caja y operación diaria.",
            "Recomendado",
            MonthlyPriceArs: 19900m,
            AnnualTotalArs: 190800m,
            AnnualMonthlyEquivalentArs: 15900m,
            AnnualSavingsArs: 48000m,
            IsAvailableForCheckout: true,
            Highlights:
            [
                "Todo lo incluido en Recetas y Costos",
                "Punto de Venta (POS) con descuentos y pagos mixtos",
                "Apertura, movimientos manuales, arqueo y cierre de caja",
                "Historial de ventas/cajas, anulaciones, devoluciones y resumen diario"
            ]),
        new(
            PlanTier.Salon,
            "salon",
            "Salón y Producción",
            "Mesas con celular, comandas de cocina y elaboración por lotes.",
            "Local completo",
            MonthlyPriceArs: 34900m,
            AnnualTotalArs: 334800m,
            AnnualMonthlyEquivalentArs: 27900m,
            AnnualSavingsArs: 84000m,
            IsAvailableForCheckout: true,
            Highlights:
            [
                "Todo lo incluido en Local en Marcha",
                "Salón, mesas y vista móvil para mozos",
                "Comandas y pantalla de cocina / barra (KDS)",
                "Órdenes de producción por lotes y elaboración anticipada"
            ])
    ];

    private static readonly IReadOnlyDictionary<PlanTier, BillingPlanDefinition> ByTier =
        Plans.ToDictionary(p => p.Tier);

    public static IReadOnlyList<BillingPlanDefinition> GetAll() => Plans;

    public static BillingPlanDefinition Get(PlanTier tier)
    {
        if (!ByTier.TryGetValue(tier, out var definition))
        {
            throw new InvalidOperationException("Plan comercial inválido.");
        }

        return definition;
    }

    public static decimal GetAmountArs(PlanTier tier, BillingCycle cycle)
    {
        var plan = Get(tier);
        return cycle switch
        {
            BillingCycle.Monthly => plan.MonthlyPriceArs,
            BillingCycle.Annual => plan.AnnualTotalArs,
            _ => throw new InvalidOperationException("Ciclo de facturación inválido.")
        };
    }

    public static int GetFrequencyMonths(BillingCycle cycle) => cycle switch
    {
        BillingCycle.Monthly => 1,
        BillingCycle.Annual => 12,
        _ => throw new InvalidOperationException("Ciclo de facturación inválido.")
    };

    public static string GetCycleLabel(BillingCycle cycle) => cycle switch
    {
        BillingCycle.Monthly => "Mensual",
        BillingCycle.Annual => "Anual",
        _ => cycle.ToString()
    };

    public static DateTime ComputePeriodEndUtc(DateTime fromUtc, BillingCycle cycle) => cycle switch
    {
        BillingCycle.Monthly => fromUtc.AddMonths(1),
        BillingCycle.Annual => fromUtc.AddYears(1),
        _ => throw new InvalidOperationException("Ciclo de facturación inválido.")
    };
}
