using System.Text;
using GastroApp.Models;
using GastroApp.Shared.Pos;

namespace GastroApp.Services;

/// <summary>What the owner should know without looking for it. Everything is derived when it is asked for, never stored.</summary>
public class ManagementNoticeService(ITenantStorageAccessor storageAccessor, ManagementReportService reports, OrderService orders)
{
    /// <summary>What a day is compared with.</summary>
    public const int UsualDays = 28;
    public const int MinCancellations = 3;
    public const decimal MinDiscountPercent = 5m;
    private const int TopProducts = 3;

    /// <summary>Orders that are taking too long now.</summary>
    public async Task<IReadOnlyList<ManagementNotice>> GetLateOrdersAsync(User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<Order> active;
        try { active = await orders.GetActiveAsync(actor, branchId, cancellationToken); }
        catch (PlanAccessDeniedException) { return []; }
        var limit = Settings(storageAccessor.GetCurrent()).LateOrderMinutes;
        var now = DateTime.UtcNow;
        var late = active.Where(o => IsLate(o, now, limit)).ToList();
        if (late.Count == 0) return [];
        var names = string.Join(", ", late.Take(3).Select(o => string.IsNullOrWhiteSpace(o.Reference) ? $"#{o.Number}" : $"#{o.Number} {o.Reference}"));
        return [new(true, late.Count == 1 ? "Un pedido demorado" : $"{late.Count} pedidos demorados",
            late.Count > 3 ? $"{names} y {late.Count - 3} más" : names, "Ver pedidos", "/orders")];
    }

    internal static bool IsLate(Order order, DateTime nowUtc, int limitMinutes) =>
        order is { DeliveredAtUtc: null, CancelledAtUtc: null }
        && (order.PromisedAtUtc is { } promised
            ? nowUtc > promised
            : nowUtc - order.TakenAtUtc > TimeSpan.FromMinutes(limitMinutes));

    /// <summary>What was out of the ordinary in the cash and the sales of a business day.</summary>
    public IReadOnlyList<ManagementNotice> GetDay(DateOnly day, User? actor)
    {
        storageAccessor.RequireModuleAccess(AppModule.PosAndCash);
        var storage = storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        storage.RequireLivePermission(actor, Permission.ViewReports);
        var settings = Settings(storage);
        DateOnly DayOf(DateTime moment) => DateOnly.FromDateTime(settings.BusinessDayOf(moment));
        bool IsUsual(DateOnly other) => other < day && other >= day.AddDays(-UsualDays);
        var notices = new List<ManagementNotice>();

        foreach (var register in storage.CashRegisters.Where(r => r is { IsOpen: false, CloseDate: not null } && r.Difference != 0m && DayOf(r.CloseDate.Value) == day))
            notices.Add(new(true, $"{(register.Difference > 0m ? "Sobró" : "Faltó")} plata en {register.PointName}: {PosFormat.Money(Math.Abs(register.Difference))}",
                $"Sesión #{register.Id} · se esperaban {PosFormat.Money(register.ExpectedAmount)} y se contaron {PosFormat.Money(register.FinalAmount)}",
                "Ver caja", $"/cash/history/{register.Id}"));

        foreach (var register in storage.CashRegisters.Where(r => r.IsOpen && DayOf(r.OpenDate) < day))
            notices.Add(new(false, $"{register.PointName} sigue abierta desde el {register.OpenDate:dd/MM}", $"Sesión #{register.Id} sin contar ni cerrar", "Ir a caja", "/cash"));

        // Days without sales say nothing about what is usual.
        var workedDays = storage.Sales.Select(s => DayOf(s.Date)).Where(IsUsual).Distinct().Count();

        var cancelled = storage.Sales.Where(s => s is { Status: SaleStatus.Cancelled, CancelledAt: not null })
            .Select(s => (Sale: s, Day: DayOf(s.CancelledAt!.Value))).ToList();
        var today = cancelled.Where(c => c.Day == day).Select(c => c.Sale).ToList();
        var usual = workedDays == 0 ? 0m : (decimal)cancelled.Count(c => IsUsual(c.Day)) / workedDays;
        if (today.Count >= MinCancellations && today.Count > 2m * usual)
            notices.Add(new(true, $"{today.Count} anulaciones hechas en el día por {PosFormat.Money(today.Sum(s => s.Total))}",
                $"{Usually(workedDays, $"{Number(usual)} por día")} Anuló: {string.Join(", ", today.GroupBy(s => s.CancelledByUsername ?? "sin registro").OrderByDescending(g => g.Count()).Select(g => $"{g.Key} ({g.Count()})"))}",
                "Ver ventas", "/sales/history"));

        decimal DiscountPercent(Func<DateOnly, bool> included)
        {
            var sales = storage.Sales.Where(s => s.Status == SaleStatus.Completed && included(DayOf(s.Date))).ToList();
            var gross = sales.Sum(s => s.Items.Sum(i => i.GrossSubtotal));
            return gross > 0m ? (gross - sales.Sum(s => s.Total)) / gross * 100m : 0m;
        }
        var discounts = DiscountPercent(d => d == day);
        var usualDiscounts = DiscountPercent(IsUsual);
        if (discounts >= MinDiscountPercent && discounts > 2m * usualDiscounts)
            notices.Add(new(false, $"Descuentos por el {Number(discounts)}% de lo vendido", Usually(workedDays, $"{Number(usualDiscounts)}%"), "Ver ventas", "/sales/history"));

        return notices;
    }

    /// <summary>The day in a few lines, to send by message.</summary>
    public async Task<string> GetDailyCloseTextAsync(DateOnly day, User? actor, int branchId, CancellationToken cancellationToken = default)
    {
        var report = await reports.GetAsync(day, day, actor, branchId, cancellationToken);
        var notices = GetDay(day, actor);
        var text = new StringBuilder();
        var storage = storageAccessor.GetCurrent();
        using var workspace = storage.EnterScope();
        var settings = Settings(storage);
        text.Append("Cierre del ").Append(day.ToString("dd'/'MM'/'yyyy"));
        if (!string.IsNullOrWhiteSpace(settings.CommercialName)) text.Append(" · ").Append(settings.CommercialName.Trim());
        text.Append("\n\n");

        if (report.Total.Sales == 0) text.Append("Sin ventas.\n");
        else
        {
            text.Append($"Ventas: {Money(report.Total.Net)} en {report.Total.Sales} {(report.Total.Sales == 1 ? "operación" : "operaciones")}\n");
            text.Append($"Ticket promedio: {Money(report.Total.AverageTicket ?? 0m)}\n");
        }
        if (report.Discounts != 0m) text.Append($"Descuentos: {Money(report.Discounts)}\n");
        if (report.Refunded != 0m) text.Append($"Devoluciones: {Money(report.Refunded)}\n");
        if (report.CancelledCount > 0) text.Append($"Anuladas: {report.CancelledCount} por {Money(report.CancelledTotal)}\n");
        if (report.Expenses != 0m) text.Append($"Gastos cargados: {Money(report.Expenses)}\n");
        if (report.Total.Sales > 0 && report.Total.WithoutCost == 0m) text.Append($"Quedó, según los costos cargados: {Money(report.Result)}\n");

        Section(text, "Cobrado por medio", report.Groups[ReportGrouping.PaymentMethod].Select(r => $"{r.Name}: {Money(r.Net)}"));
        var channels = report.Groups[ReportGrouping.Channel];
        if (channels.Count > 1) Section(text, "Por canal", channels.Select(r => $"{r.Name}: {Money(r.Net)}"));
        Section(text, "Lo más vendido", report.Groups[ReportGrouping.Product].Where(r => r.Units > 0).OrderByDescending(r => r.Units).ThenBy(r => r.Name).Take(TopProducts).Select(r => $"{r.Name}: {r.Units}"));

        Section(text, "Caja", storage.CashRegisters
            .Where(r => r is { IsOpen: false, CloseDate: not null } && DateOnly.FromDateTime(settings.BusinessDayOf(r.CloseDate.Value)) == day)
            .OrderBy(r => r.CloseDate)
            .Select(r => $"{r.PointName}: se contaron {Money(r.FinalAmount)}, {(r.Difference == 0m ? "sin diferencia" : $"{(r.Difference > 0m ? "sobraron" : "faltaron")} {Money(Math.Abs(r.Difference))}")}"));
        // The difference of each register is already above.
        Section(text, "Para revisar", notices.Where(n => !n.Href.StartsWith("/cash/history/", StringComparison.Ordinal)).Select(n => n.Title));
        return text.ToString().TrimEnd();
    }

    private static void Section(StringBuilder text, string title, IEnumerable<string> lines)
    {
        var list = lines.ToList();
        if (list.Count > 0) text.Append('\n').Append(title).Append('\n').AppendJoin('\n', list.Select(l => "- " + l)).Append('\n');
    }

    private static string Usually(int workedDays, string usual) => workedDays == 0 ? "Todavía no hay días anteriores para comparar." : $"Lo habitual es {usual}.";
    private static string Money(decimal value) => PosFormat.Money(Math.Round(value, 2));
    private static string Number(decimal value) => value.ToString("0.#", PosFormat.ArgentineNumbers);
    private static BusinessOperationalSettings Settings(DataStorageService storage) => storage.BusinessSettings.Operational ?? new();
}
