using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

/// <summary>What the owner is told without asking.</summary>
public partial class AccountServiceTests
{
    private static ManagementNoticeService NoticesOf(Setup s) => new(new FixedStorage(s.Storage), ReportsOf(s), s.Orders);

    private static Sale SellAt(Setup s, DateTime date, bool cancelled = false, decimal discountPercent = 0m)
    {
        var sale = CounterSale(s, 1, (PaymentMethod.Cash, 100m - discountPercent));
        (sale.DiscountType, sale.DiscountValue) = discountPercent > 0m ? (DiscountType.Percentage, discountPercent) : (DiscountType.None, 0m);
        s.Sales.Add(sale, s.Owner);
        if (cancelled) s.Sales.Cancel(sale.Id, "prueba", s.Owner);
        sale = s.Storage.Sales.Single(x => x.Id == sale.Id);
        sale.Date = date;
        if (cancelled) sale.CancelledAt = date;
        return sale;
    }

    [Fact]
    public async Task ADay_IsComparedWithTheUsual()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var now = BusinessClock.Now;
        var today = DateOnly.FromDateTime(now);
        var notices = NoticesOf(s);

        SellAt(s, now);
        SellAt(s, now, cancelled: true);
        SellAt(s, now, cancelled: true);
        Assert.Empty(notices.GetDay(today, s.Owner));

        SellAt(s, now, cancelled: true);
        var notice = Assert.Single(notices.GetDay(today, s.Owner));
        Assert.Contains("3 anulaciones", notice.Title);
        Assert.Contains("Todavía no hay días", notice.Detail);

        // Two every day make three nothing special, but not what was sold with a discount.
        for (var day = 1; day <= 2; day++)
        {
            SellAt(s, now.AddDays(-day), cancelled: true);
            SellAt(s, now.AddDays(-day), cancelled: true);
        }
        Assert.Empty(notices.GetDay(today, s.Owner));
        SellAt(s, now, discountPercent: 20m);
        Assert.Contains("10%", Assert.Single(notices.GetDay(today, s.Owner)).Title);
        Assert.Throws<UnauthorizedAccessException>(() => notices.GetDay(today, s.Waiter));
    }

    [Fact]
    public async Task ADifferenceInTheCash_IsTold_AndTheCloseIsWritten()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var today = DateOnly.FromDateTime(BusinessClock.Today);
        s.Storage.BusinessSettings.Operational!.CommercialName = "La Esquina";
        SellAt(s, BusinessClock.Now);
        var register = s.Storage.CurrentCashRegister!;
        register.OpenDate = register.OpenDate.AddDays(-1);
        Assert.Contains("sigue abierta", Assert.Single(NoticesOf(s).GetDay(today, s.Owner)).Title);

        (register.IsOpen, register.CloseDate, register.ExpectedAmount, register.FinalAmount) = (false, BusinessClock.Now, 100m, 80m);
        Assert.Equal((true, $"/cash/history/{register.Id}"), Assert.Single(NoticesOf(s).GetDay(today, s.Owner)) is var n ? (n.Urgent, n.Href) : default);
        Assert.Empty(NoticesOf(s).GetDay(today.AddDays(-1), s.Owner));

        var text = await NoticesOf(s).GetDailyCloseTextAsync(today, s.Owner, database.BranchId);
        foreach (var expected in new[] { "La Esquina", "Ventas: $ 100 en 1 operación", "- Efectivo: $ 100", $"- {s.Product.Name}: 1", "faltaron $ 20" })
            Assert.Contains(expected, text);
        Assert.DoesNotContain("Para revisar", text);
        Assert.Contains("Sin ventas.", await NoticesOf(s).GetDailyCloseTextAsync(today.AddDays(-1), s.Owner, database.BranchId));
    }

    [Fact]
    public async Task AnOrder_IsLate_AfterItsTime()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await s.Send(s.Round("Mesa 9"));
        Assert.Empty(await NoticesOf(s).GetLateOrdersAsync(s.Owner, database.BranchId));

        var now = DateTime.UtcNow;
        Order Taken(int minutes, int? promisedIn = null) => new() { TakenAtUtc = now.AddMinutes(-minutes), PromisedAtUtc = promisedIn is int m ? now.AddMinutes(m) : null };
        Assert.True(ManagementNoticeService.IsLate(Taken(31), now, 30));
        Assert.False(ManagementNoticeService.IsLate(Taken(29), now, 30));
        Assert.False(ManagementNoticeService.IsLate(Taken(300, promisedIn: 10), now, 30));
        Assert.True(ManagementNoticeService.IsLate(Taken(5, promisedIn: -1), now, 30));

        s.Storage.BusinessSettings.Operational!.LateOrderMinutes = -1;
        Assert.Contains("Mesa 9", Assert.Single(await NoticesOf(s).GetLateOrdersAsync(s.Owner, database.BranchId)).Detail);
    }
}
