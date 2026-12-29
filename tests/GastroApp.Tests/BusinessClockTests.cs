using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Tests;

/// <summary>Dates are Argentine time on any server, and the business day can end after midnight.</summary>
public class BusinessClockTests
{
    [Fact]
    public void LateNightSale_KeepsItsArgentineDay()
    {
        var utc = new DateTime(2026, 12, 29, 1, 30, 0, DateTimeKind.Utc);

        var local = BusinessClock.FromUtc(utc);

        Assert.Equal(new DateTime(2026, 12, 28, 22, 30, 0), local);
        Assert.Equal(DateTimeKind.Unspecified, local.Kind);
        Assert.Equal(utc, BusinessClock.ToUtc(local));
        Assert.Equal(utc, BusinessClock.ToUtc(utc));
    }

    [Fact]
    public async Task Database_StoresMomentsInUtc_AndKeepsCalendarDates()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<GastroDbContext>().UseSqlite(connection).Options;
        await using var db = new GastroDbContext(options);

        object? Stored<TEntity>(string property, DateTime value) =>
            db.Model.FindEntityType(typeof(TEntity))!.FindProperty(property)!.GetTypeMapping().Converter!.ConvertToProvider(value);
        object? Loaded<TEntity>(string property, DateTime value) =>
            db.Model.FindEntityType(typeof(TEntity))!.FindProperty(property)!.GetTypeMapping().Converter!.ConvertFromProvider(value);
        var night = new DateTime(2026, 12, 28, 22, 30, 0);
        var day = new DateTime(2026, 12, 28);

        Assert.Equal(night.AddHours(3), Stored<Sale>(nameof(Sale.Date), night));
        Assert.Equal(night, Loaded<Sale>(nameof(Sale.Date), night.AddHours(3)));
        Assert.Equal(night, Loaded<CashRegister>(nameof(CashRegister.CloseDate), night.AddHours(3)));
        Assert.Equal(day, Stored<Invoice>(nameof(Invoice.Date), day));
        Assert.Equal(day, Loaded<DailySummary>(nameof(DailySummary.Date), day));
        Assert.Equal(night, Stored<Business>(nameof(Business.CreatedAtUtc), DateTime.SpecifyKind(night, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(6, 2)]
    public void SalesAfterMidnight_BelongToTheDayTheBusinessOpened(int startHour, int expectedSales)
    {
        var storage = DataStorageService.CreatePostgresBacked();
        var admin = new User { Id = storage.GetNextUserId(), Username = "duenio", PasswordHash = "hash", Role = UserRole.Owner, IsActive = true };
        storage.Users.Add(admin);
        storage.BusinessSettings.Operational = new BusinessOperationalSettings { BusinessDayStartHour = startHour };
        var friday = new DateTime(2026, 12, 25);
        foreach (var date in new[] { friday.AddHours(23), friday.AddHours(26), friday.AddHours(31) })
            storage.Sales.Add(new Sale { Id = storage.GetNextSaleId(), Date = date, Items = [new SaleItem { ProductName = "Pinta", Price = 10m, Quantity = 1 }] });

        Assert.Equal(expectedSales, new SaleService(storage).GetReport(friday).SalesCount);
        Assert.Equal(expectedSales, new SaleHistoryService(storage).GetHistory(new SaleHistoryFilter(friday, friday), admin).TotalCount);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(13)]
    public void BusinessDayStart_OutOfRange_IsRejected(int hour)
    {
        var storage = DataStorageService.CreatePostgresBacked();
        var admin = new User { Id = storage.GetNextUserId(), Username = "duenio", PasswordHash = "hash", Role = UserRole.Owner, IsActive = true };
        storage.Users.Add(admin);

        Assert.Throws<InvalidOperationException>(() => new BusinessSettingsService(storage, new RecipeService(storage, new InvoiceService(storage)))
            .UpdateOperationalSettings(new BusinessOperationalSettings { BusinessDayStartHour = hour }, admin));
    }
}
