using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>
/// What a business keeps when it changes plan: free time already granted, or money paid for time it has not used.
/// Money is converted into time on the new plan, because the provider charges a fixed amount from a start date.
/// </summary>
public sealed record PlanChangeCredit(decimal AmountArs, DateTime? FreeUntilUtc)
{
    /// <summary>Mercado Pago rejects a start date more than two years ahead.</summary>
    private const int MaximumDeferralYears = 2;

    private static readonly TimeSpan MinimumDeferral = TimeSpan.FromHours(1);

    public static PlanChangeCredit None { get; } = new(0m, null);

    /// <summary>Value of the unused part of a payment that covers from <paramref name="fromUtc"/> to <paramref name="toUtc"/>.</summary>
    public static PlanChangeCredit FromUnusedTime(decimal amountArs, DateTime fromUtc, DateTime toUtc, DateTime utcNow)
    {
        if (amountArs <= 0m || toUtc <= fromUtc || toUtc <= utcNow)
        {
            return None;
        }

        var unusedShare = Math.Min(1m, (decimal)(toUtc - utcNow).Ticks / (toUtc - fromUtc).Ticks);
        return new PlanChangeCredit(decimal.Round(amountArs * unusedShare, 2), null);
    }

    /// <summary>First debit of the new plan, or null when the provider should charge right away.</summary>
    public DateTime? ResolveFirstDebitUtc(PlanTier tier, BillingCycle cycle, DateTime utcNow)
    {
        var firstDebitUtc = FreeUntilUtc ?? utcNow;
        if (AmountArs > 0m)
        {
            var cycleLength = BillingPlanCatalog.ComputePeriodEndUtc(utcNow, cycle) - utcNow;
            var cyclesCovered = AmountArs / BillingPlanCatalog.GetAmountArs(tier, cycle);
            firstDebitUtc = utcNow.AddTicks((long)(cycleLength.Ticks * cyclesCovered));
        }

        return firstDebitUtc > utcNow.Add(MinimumDeferral)
            ? DateTime.SpecifyKind(firstDebitUtc, DateTimeKind.Utc)
            : null;
    }

    public static bool IsBeyondProviderLimit(DateTime? firstDebitUtc, DateTime utcNow)
        => firstDebitUtc > utcNow.AddYears(MaximumDeferralYears);
}
