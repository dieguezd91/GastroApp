using System.Globalization;
using System.Text;
using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>What the business sold, what it cost and what was left, over any period.</summary>
public class ManagementReportService(ITenantStorageAccessor storageAccessor, ExpenseService expenses)
{
    public const int MaxDays = 366;

    /// <summary>One product of a sale, or of a refund with negative figures. The discount of the sale is spread over its lines.</summary>
    private sealed record Entry(Sale Sale, DateOnly Day, string Product, string Category, bool IsProduct, int Units, decimal Net, decimal Vat, decimal? Cost);

    /// <summary>Money that entered, or left with negative figures, by one method.</summary>
    private sealed record Payment(Sale Sale, DateOnly Day, PaymentMethod Method, decimal Amount, decimal Share, decimal Fee);

    private sealed class Period
    {
        public required List<Entry> Entries { get; init; }
        public required List<Payment> Payments { get; init; }
        public required Dictionary<Sale, decimal> ChannelFees { get; init; }
        public required List<Sale> Completed { get; init; }
        public required List<Sale> Cancelled { get; init; }
        public decimal Refunded { get; init; }
        public decimal Waste { get; init; }
        public bool HasEstimatedCosts { get; init; }
    }

    public async Task<ManagementReport> GetAsync(DateOnly from, DateOnly to, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        RequireRange(from, to);
        var spent = await expenses.GetAsync(from, to, actor, branchId, cancellationToken);
        var period = Read(from, to, actor);
        var total = Row("Total", period.Entries, period.Payments.Sum(p => p.Fee) + period.ChannelFees.Values.Sum(), period.Completed.Count);
        var gross = period.Completed.Sum(s => s.Items.Sum(i => i.GrossSubtotal));
        var groups = new Dictionary<ReportGrouping, IReadOnlyList<ReportRow>>
        {
            [ReportGrouping.Channel] = BySale(period, (sale, _) => ChannelName(sale.Channel)),
            [ReportGrouping.PaymentMethod] = ByPaymentMethod(period),
            [ReportGrouping.Product] = ByLine(period, e => e.Product),
            [ReportGrouping.Category] = ByLine(period, e => e.Category),
            [ReportGrouping.Employee] = BySale(period, (sale, _) => sale.CreatedByUsername ?? "Sin registro"),
            [ReportGrouping.Day] = BySale(period, (_, day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).OrderBy(r => r.Name, StringComparer.Ordinal).ToList()
        };
        return new ManagementReport(from, to, gross, gross - period.Completed.Sum(s => s.Total), period.Refunded, period.Cancelled.Count,
            period.Cancelled.Sum(s => s.Total), total, period.Waste, spent.Sum(e => e.Amount), period.HasEstimatedCosts, groups, Menu(period),
            spent.GroupBy(e => e.Category).Select(g => (g.Key, g.Sum(e => e.Amount))).OrderByDescending(g => g.Item2).ToList());
    }

    /// <summary>One line per product sold or refunded, for a spreadsheet.</summary>
    public string GetCsv(DateOnly from, DateOnly to, User? actor)
    {
        RequireRange(from, to);
        var csv = new StringBuilder("Fecha;Venta;Canal;Empleado;Producto;Categoria;Unidades;Importe neto;IVA incluido;Costo;Medios de pago\r\n");
        foreach (var e in Read(from, to, actor).Entries.OrderBy(e => e.Day).ThenBy(e => e.Sale.Id))
            csv.AppendJoin(';', e.Day.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture), e.Sale.Id, ChannelName(e.Sale.Channel), CsvText(e.Sale.CreatedByUsername),
                CsvText(e.Product), CsvText(e.Category), e.Units, Number(e.Net), Number(e.Vat), e.Cost is { } cost ? Number(cost) : string.Empty,
                CsvText(string.Join(" + ", e.Sale.Payments.Select(p => p.PaymentMethod).Distinct().Select(Shared.Pos.PosFormat.PaymentLabel)))).Append("\r\n");
        return csv.ToString();
    }

    public static string ChannelName(SalesChannel channel) => channel switch
    {
        SalesChannel.Counter => "Mostrador",
        SalesChannel.Salon => "Salón",
        SalesChannel.Pickup => "Retiro",
        SalesChannel.Delivery => "Envío",
        SalesChannel.DeliveryApp => "Aplicación de delivery",
        _ => "Otro"
    };

    private static string Number(decimal value) => Math.Round(value, 2).ToString("0.00", Shared.Pos.PosFormat.ArgentineNumbers);

    /// <summary>A spreadsheet runs a text that starts like a formula.</summary>
    internal static string CsvText(string? value)
    {
        var text = value ?? string.Empty;
        if (text.Length > 0 && "=+-@\t\r".Contains(text[0])) text = "'" + text;
        return text.AsSpan().ContainsAny(";\"\r\n") ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
    }

    private static void RequireRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw new InvalidOperationException("La fecha final no puede ser anterior a la inicial.");
        if (to.DayNumber - from.DayNumber >= MaxDays) throw new InvalidOperationException("Elegí un período de hasta un año.");
    }

    private Period Read(DateOnly from, DateOnly to, User? actor)
    {
        storageAccessor.RequireModuleAccess(AppModule.PosAndCash);
        var storage = storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        storage.RequireLivePermission(actor, Permission.ViewReports);

        var settings = storage.BusinessSettings.Operational ?? new();
        var paysVat = storage.BusinessSettings.TaxCondition == TaxCondition.ResponsableInscripto;
        var products = storage.Products.ToDictionary(p => p.Id);
        var recipes = storage.Recipes.ToDictionary(r => r.Id);
        var categories = storage.ProductCategories.ToDictionary(c => c.Id, c => c.Name);
        var methodFees = settings.PaymentMethodFees.GroupBy(f => f.PaymentMethod).ToDictionary(g => g.Key, g => g.First());
        var channelFees = settings.ChannelFees.GroupBy(f => f.Channel).ToDictionary(g => g.Key, g => g.First());
        DateOnly DayOf(DateTime moment) => DateOnly.FromDateTime(settings.BusinessDayOf(moment));
        bool InPeriod(DateOnly day) => day >= from && day <= to;

        var entries = new List<Entry>();
        var payments = new List<Payment>();
        var feesOfChannel = new Dictionary<Sale, decimal>();
        var estimated = false;
        decimal waste = 0m, refunded = 0m;

        void AddEntry(Sale sale, DateOnly day, SaleItem item, int units, decimal net, decimal costedUnits)
        {
            var product = products.GetValueOrDefault(item.ProductId);
            var unitCost = item.UnitCost;
            if (unitCost == null && item.ProductId > 0)
            {
                unitCost = ProductCosts.Of(product, recipes);
                estimated |= unitCost != null;
            }
            var vat = paysVat ? net - net / (1m + item.EffectiveVatRate / 100m) : 0m;
            // Today's name groups what was sold before renaming the product.
            entries.Add(new Entry(sale, day, product?.Name ?? item.ProductName,
                item.ProductId <= 0 ? "Envíos" : product?.CategoryId is int id && categories.TryGetValue(id, out var name) ? name : "Sin categoría",
                item.ProductId > 0, units, net, vat, unitCost * costedUnits));
        }

        var inPeriod = storage.Sales.Select(s => (Sale: s, Day: DayOf(s.Date))).Where(s => InPeriod(s.Day)).ToList();
        foreach (var (sale, day) in inPeriod.Where(s => s.Sale.Status == SaleStatus.Completed))
        {
            var factor = sale.Subtotal > 0m ? sale.Total / sale.Subtotal : 0m;
            foreach (var item in sale.Items) AddEntry(sale, day, item, item.Quantity, item.Subtotal * factor, item.Quantity);
            foreach (var payment in sale.Payments)
            {
                var fee = methodFees.GetValueOrDefault(payment.PaymentMethod);
                payments.Add(new Payment(sale, day, payment.PaymentMethod, payment.Amount, sale.Total > 0m ? payment.Amount / sale.Total : 0m,
                    fee == null ? 0m : (payment.Amount + payment.TipAmount) * fee.PercentageFee / 100m + fee.FixedFee));
            }
            if (channelFees.TryGetValue(sale.Channel, out var rule)) feesOfChannel[sale] = sale.Total * rule.PercentageFee / 100m + rule.FixedFee;
        }

        var sales = storage.SaleRefunds.Count == 0 ? [] : storage.Sales.ToDictionary(s => s.Id);
        foreach (var refund in storage.SaleRefunds)
        {
            var day = DayOf(refund.Date);
            if (!InPeriod(day) || !sales.TryGetValue(refund.SaleId, out var sale)) continue;
            refunded += refund.Total;
            // What went to the bin was used anyway: only what returned to the stock stops costing.
            foreach (var line in refund.Lines.Where(l => l.SaleItemIndex >= 0 && l.SaleItemIndex < sale.Items.Count))
                AddEntry(sale, day, sale.Items[line.SaleItemIndex], -line.Quantity, -line.Amount, line.Disposition == RefundDisposition.Restock ? -line.Quantity : 0m);
            // The commission of a refunded payment is not assumed to come back.
            foreach (var payment in refund.Payments)
                payments.Add(new Payment(sale, day, payment.PaymentMethod, -payment.Amount, 0m, 0m));
        }

        var ingredients = storage.Ingredients.ToDictionary(i => i.Id);
        var costs = new Dictionary<int, decimal>();
        foreach (var movement in storage.StockMovements.Where(m => m.Type == StockMovementType.Waste && InPeriod(DayOf(m.Date))))
        {
            if (!costs.TryGetValue(movement.IngredientId, out var cost))
                costs[movement.IngredientId] = cost = ingredients.GetValueOrDefault(movement.IngredientId)?.RecipeId is int recipeId
                    ? ProductCosts.Of(recipes.GetValueOrDefault(recipeId)) ?? 0m
                    : InvoiceService.GetLastPriceForIngredient(storage, movement.IngredientId) ?? 0m;
            waste -= movement.Quantity * cost;
        }
        waste += storage.ProductionOrders.Where(o => o is { CancelledAt: null, FinishedAt: not null, Cost: > 0m } && o.Obtained < o.Quantity && InPeriod(DayOf(o.FinishedAt.Value)))
            .Sum(o => o.Cost!.Value * (o.Quantity - o.Obtained!.Value) / o.Quantity);

        return new Period
        {
            Entries = entries, Payments = payments, ChannelFees = feesOfChannel, Refunded = refunded, Waste = waste, HasEstimatedCosts = estimated,
            Completed = inPeriod.Where(s => s.Sale.Status == SaleStatus.Completed).Select(s => s.Sale).ToList(),
            Cancelled = inPeriod.Where(s => s.Sale.Status == SaleStatus.Cancelled).Select(s => s.Sale).ToList()
        };
    }

    private static ReportRow Row(string name, IEnumerable<Entry> entries, decimal fees, int sales)
    {
        var list = entries as IReadOnlyCollection<Entry> ?? entries.ToList();
        return new ReportRow(name, sales, list.Where(e => e.IsProduct).Sum(e => e.Units), list.Sum(e => e.Net), list.Sum(e => e.Vat), list.Sum(e => e.Cost ?? 0m), fees,
            list.Where(e => e is { IsProduct: true, Cost: null }).Sum(e => e.Net));
    }

    private static List<ReportRow> BySale(Period period, Func<Sale, DateOnly, string> nameOf)
    {
        // The commissions belong to the day of the sale, and a refund can be the only thing of its day.
        var fees = period.Payments.Select(p => (Key: nameOf(p.Sale, p.Day), p.Fee))
            .Concat(period.Entries.DistinctBy(e => e.Sale).Where(e => period.ChannelFees.ContainsKey(e.Sale)).Select(e => (nameOf(e.Sale, e.Day), period.ChannelFees[e.Sale])))
            .GroupBy(f => f.Item1).ToDictionary(g => g.Key, g => g.Sum(f => f.Item2));
        return period.Entries.GroupBy(e => nameOf(e.Sale, e.Day))
            .Select(g => Row(g.Key, g, fees.GetValueOrDefault(g.Key), g.Where(e => e.Net > 0m || e.Units > 0).Select(e => e.Sale).Distinct().Count()))
            .OrderByDescending(r => r.Net).ToList();
    }

    /// <summary>Commissions are of the whole sale, so they are spread over its products by what each one brought.</summary>
    private static List<ReportRow> ByLine(Period period, Func<Entry, string> nameOf)
    {
        var feeOf = FeePerEntry(period);
        return period.Entries.GroupBy(nameOf)
            .Select(g => Row(g.Key, g, g.Sum(feeOf), g.Where(e => e.Units > 0).Select(e => e.Sale).Distinct().Count()))
            .OrderByDescending(r => r.Net).ToList();
    }

    private static Func<Entry, decimal> FeePerEntry(Period period)
    {
        var fees = period.Payments.GroupBy(p => p.Sale).ToDictionary(g => g.Key, g => g.Sum(p => p.Fee) + period.ChannelFees.GetValueOrDefault(g.Key));
        return e => e.Units > 0 && e.Sale.Total > 0m ? fees.GetValueOrDefault(e.Sale) * e.Net / e.Sale.Total : 0m;
    }

    /// <summary>A sale paid in two ways gives each method its part of the cost.</summary>
    private static List<ReportRow> ByPaymentMethod(Period period)
    {
        var sold = period.Entries.Where(e => e.Units > 0).GroupBy(e => e.Sale).ToDictionary(g => g.Key, g => Row(string.Empty, g, 0m, 1));
        var refunds = period.Entries.Where(e => e.Units < 0).GroupBy(e => e.Sale).ToDictionary(g => g.Key, g => Row(string.Empty, g, 0m, 0));
        var parts = period.Payments.Select(p =>
        {
            var isRefund = p.Amount < 0m;
            var row = (isRefund ? refunds : sold).GetValueOrDefault(p.Sale);
            var share = isRefund ? row is { Net: < 0m } ? p.Amount / row.Net : 0m : p.Share;
            return (p.Method, p.Sale, p.Amount, p.Fee, IsRefund: isRefund, Vat: (row?.Vat ?? 0m) * share, Cost: (row?.Cost ?? 0m) * share, Unknown: (row?.WithoutCost ?? 0m) * share);
        });
        var rows = parts.GroupBy(p => p.Method).Select(g => new ReportRow(Shared.Pos.PosFormat.PaymentLabel(g.Key),
            g.Where(p => !p.IsRefund).Select(p => p.Sale).Distinct().Count(), 0, g.Sum(p => p.Amount), g.Sum(p => p.Vat), g.Sum(p => p.Cost),
            g.Sum(p => p.Fee + (p.Sale.Total > 0m && !p.IsRefund ? period.ChannelFees.GetValueOrDefault(p.Sale) * p.Amount / p.Sale.Total : 0m)), g.Sum(p => p.Unknown)));
        return rows.OrderByDescending(r => r.Net).ToList();
    }

    /// <summary>
    /// Compares each product with the rest of the period: it sells well with at least 70% of the average units, and leaves
    /// well when a unit leaves at least what the average unit leaves.
    /// </summary>
    private static List<MenuItem> Menu(Period period)
    {
        var feeOf = FeePerEntry(period);
        var products = period.Entries.Where(e => e is { IsProduct: true, Cost: not null }).GroupBy(e => e.Product)
            .Select(g => (Name: g.Key, Units: g.Sum(e => e.Units), Margin: g.Sum(e => e.Net - e.Vat - e.Cost!.Value - feeOf(e)))).Where(p => p.Units > 0).ToList();
        if (products.Count < 2) return [];
        var units = products.Sum(p => p.Units);
        var popular = 0.7m * units / products.Count;
        var average = products.Sum(p => p.Margin) / units;
        return products.Select(p => new MenuItem(p.Name, p.Units, p.Margin / p.Units, (p.Units >= popular, p.Margin / p.Units >= average) switch
        {
            (true, true) => MenuVerdict.Star,
            (true, false) => MenuVerdict.LowMargin,
            (false, true) => MenuVerdict.Unnoticed,
            _ => MenuVerdict.Review
        })).OrderBy(p => p.Verdict).ThenByDescending(p => p.Units).ToList();
    }
}

/// <summary>What a unit of a product costs today: its recipe, or the cost written by hand.</summary>
internal static class ProductCosts
{
    public static decimal? Of(Product? product, IReadOnlyDictionary<int, Recipe> recipes) =>
        product == null ? null
        : product.RecipeId is int id && recipes.TryGetValue(id, out var recipe) && Of(recipe) is { } cost ? cost
        : product.Cost > 0m ? product.Cost : null;

    public static decimal? Of(Recipe? recipe) => recipe is { HasUnknownCost: false, UnitCost: > 0m } ? recipe.UnitCost : null;
}
