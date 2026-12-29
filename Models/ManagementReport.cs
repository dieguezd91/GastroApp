namespace GastroApp.Models;

public enum ReportGrouping
{
    Channel,
    PaymentMethod,
    Product,
    Category,
    Employee,
    Day
}

/// <summary>
/// What a group of sales left. Refunds are already subtracted, on the day they were made.
/// </summary>
/// <param name="Net">Collected minus refunded, with IVA.</param>
/// <param name="Vat">IVA inside <paramref name="Net"/>, only when the business has to pay it.</param>
/// <param name="Cost">Of what was sold with a known cost.</param>
/// <param name="Fees">Commissions of the payment methods and of the channel, with today's settings.</param>
/// <param name="WithoutCost">Part of <paramref name="Net"/> whose cost is unknown, so its margin is overstated.</param>
public sealed record ReportRow(string Name, int Sales, int Units, decimal Net, decimal Vat, decimal Cost, decimal Fees, decimal WithoutCost)
{
    public decimal Margin => Net - Vat - Cost - Fees;
    /// <summary>Over what the business keeps after IVA; null when nothing was sold.</summary>
    public decimal? MarginPercent => Net - Vat > 0m ? Math.Round(Margin / (Net - Vat) * 100m, 1) : null;
    public decimal? AverageTicket => Sales > 0 ? Net / Sales : null;
}

public enum MenuVerdict
{
    /// <summary>Sells well and leaves a good margin.</summary>
    Star,
    /// <summary>Sells well and leaves little.</summary>
    LowMargin,
    /// <summary>Leaves a good margin and sells little.</summary>
    Unnoticed,
    /// <summary>Sells little and leaves little.</summary>
    Review
}

public sealed record MenuItem(string Name, int Units, decimal UnitMargin, MenuVerdict Verdict);

/// <summary>Totals of a period and its sales grouped in every way. Derived, never stored.</summary>
public sealed record ManagementReport(DateOnly From, DateOnly To, decimal Gross, decimal Discounts, decimal Refunded, int CancelledCount, decimal CancelledTotal,
    ReportRow Total, decimal Waste, decimal Expenses, bool HasEstimatedCosts,
    IReadOnlyDictionary<ReportGrouping, IReadOnlyList<ReportRow>> Groups, IReadOnlyList<MenuItem> Menu,
    IReadOnlyList<(string Category, decimal Amount)> ExpensesByCategory)
{
    /// <summary>What is left after the waste and the expenses.</summary>
    public decimal Result => Total.Margin - Waste - Expenses;
}
