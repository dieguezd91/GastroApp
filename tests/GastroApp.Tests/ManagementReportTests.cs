using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

/// <summary>What was sold, what it cost and what was left.</summary>
public partial class AccountServiceTests
{
    private static ManagementReportService ReportsOf(Setup s) => new(new FixedStorage(s.Storage), new ExpenseService(new FixedStorage(s.Storage), s.Database));

    private static Sale CounterSale(Setup s, int quantity, params (PaymentMethod Method, decimal Amount)[] payments) => new()
    {
        ClientOperationId = Guid.NewGuid(),
        Items = [new SaleItem { ProductId = s.Product.Id, ProductName = s.Product.Name, Price = s.Product.Price, Quantity = quantity }],
        Payments = payments.Select(p => new SalePayment { PaymentMethod = p.Method, Amount = p.Amount, ReceivedAmount = p.Method == PaymentMethod.Cash ? p.Amount : null }).ToList()
    };

    [Fact]
    public async Task AReport_SubtractsWhatEverySaleCost()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var today = DateOnly.FromDateTime(BusinessClock.Today);
        var recipe = s.Storage.Recipes.Single(r => r.Id == s.Product.RecipeId);
        (recipe.UnitCost, recipe.HasUnknownCost) = (40m, false);
        var settings = s.Storage.BusinessSettings.Operational;
        settings.PaymentMethodFees = [new() { PaymentMethod = PaymentMethod.CreditCard, PercentageFee = 10m }];
        settings.ChannelFees = [new() { Channel = SalesChannel.Salon, PercentageFee = 0m, FixedFee = 5m }];

        await s.Send(s.Round());
        await s.ChargeAllAsync();
        var split = CounterSale(s, 2, (PaymentMethod.Cash, 50m), (PaymentMethod.CreditCard, 150m));
        s.Sales.Add(split, s.Owner);
        // A later price increase does not change what was already sold.
        recipe.UnitCost = 90m;
        await new ExpenseService(new FixedStorage(s.Storage), database).AddAsync(Guid.NewGuid(), today, "Alquiler", null, 70.5m, s.Owner, database.BranchId);

        var report = await ReportsOf(s).GetAsync(today, today, s.Owner, database.BranchId);
        Assert.Equal((400m, 160m, 20m, 220m, 149.5m), (report.Total.Net, report.Total.Cost, report.Total.Fees, report.Total.Margin, report.Result));
        Assert.Equal((2, 4, 200m, false), (report.Total.Sales, report.Total.Units, report.Total.AverageTicket, report.HasEstimatedCosts));
        var channels = report.Groups[ReportGrouping.Channel].ToDictionary(r => r.Name);
        Assert.Equal((115m, 105m), (channels["Salón"].Margin, channels["Mostrador"].Margin));
        var methods = report.Groups[ReportGrouping.PaymentMethod].ToDictionary(r => r.Name);
        Assert.Equal((250m, 100m, 5m, 145m), (methods["Efectivo"].Net, methods["Efectivo"].Cost, methods["Efectivo"].Fees, methods["Efectivo"].Margin));
        Assert.Equal((150m, 60m, 15m), (methods["Tarjeta de crédito"].Net, methods["Tarjeta de crédito"].Cost, methods["Tarjeta de crédito"].Fees));
        Assert.All(report.Groups.Values, rows => Assert.Equal((400m, 160m, 20m), (rows.Sum(r => r.Net), rows.Sum(r => r.Cost), rows.Sum(r => r.Fees))));
        Assert.Equal((SalesChannel.Salon, 40m), database.Reload().Sales.Where(x => x.AccountId != null).Select(x => (x.Channel, x.Items[0].UnitCost!.Value)).Single());

        var csv = ReportsOf(s).GetCsv(today, today, s.Owner).Split("\r\n");
        Assert.Contains("Mostrador", csv[2]);
        Assert.EndsWith("2;200,00;0,00;80,00;Efectivo + Tarjeta de crédito", csv[2]);
    }

    [Fact]
    public async Task ARefund_IsSubtracted_AndOnlyWhatReturnedStopsCosting()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var today = DateOnly.FromDateTime(BusinessClock.Today);
        var recipe = s.Storage.Recipes.Single(r => r.Id == s.Product.RecipeId);
        (recipe.UnitCost, recipe.HasUnknownCost) = (40m, false);
        s.Storage.BusinessSettings.TaxCondition = TaxCondition.ResponsableInscripto;
        var sale = CounterSale(s, 4, (PaymentMethod.Cash, 400m));
        s.Sales.Add(sale, s.Owner);
        s.Sales.Refund(sale.Id, "prueba", [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Disposition = RefundDisposition.Restock }],
            [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 100m }], s.Owner);
        s.Sales.Refund(sale.Id, "prueba", [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Disposition = RefundDisposition.Waste }],
            [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 100m }], s.Owner);

        var report = await ReportsOf(s).GetAsync(today, today, s.Owner, database.BranchId);
        Assert.Equal((200m, 200m, 120m, 2), (report.Refunded, report.Total.Net, report.Total.Cost, report.Total.Units));
        Assert.Equal(Math.Round(200m - 200m / 1.21m, 6), Math.Round(report.Total.Vat, 6));
        foreach (var rows in report.Groups.Values)
        {
            Assert.Equal((200m, 120m), (rows.Sum(r => r.Net), Math.Round(rows.Sum(r => r.Cost), 6)));
            Assert.Equal(1, rows.Sum(r => r.Sales));
        }

        // What was sold without a known cost is told apart.
        recipe.HasUnknownCost = true;
        s.Product.Cost = null;
        s.Sales.Add(CounterSale(s, 1, (PaymentMethod.Cash, 100m)), s.Owner);
        Assert.Equal(100m, (await ReportsOf(s).GetAsync(today, today, s.Owner, database.BranchId)).Total.WithoutCost);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ReportsOf(s).GetAsync(today, today, s.Waiter, database.BranchId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReportsOf(s).GetAsync(today, today.AddDays(-1), s.Owner, database.BranchId));
    }

    [Fact]
    public async Task TheMenu_CountsTheCommissions()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var today = DateOnly.FromDateTime(BusinessClock.Today);
        var recipe = s.Storage.Recipes.Single(r => r.Id == s.Product.RecipeId);
        (recipe.UnitCost, recipe.HasUnknownCost) = (40m, false);
        s.Storage.BusinessSettings.Operational.PaymentMethodFees = [new() { PaymentMethod = PaymentMethod.CreditCard, PercentageFee = 10m }];
        var other = new Product { Id = s.Storage.Products.Max(p => p.Id) + 1, Name = "Agua", Price = 100m, Cost = 40m, CategoryId = s.Product.CategoryId, IsActive = true };
        s.Storage.Products.Add(other);
        s.Sales.Add(CounterSale(s, 1, (PaymentMethod.Cash, 100m)), s.Owner);
        var byCard = CounterSale(s, 1, (PaymentMethod.CreditCard, 100m));
        (byCard.Items[0].ProductId, byCard.Items[0].ProductName) = (other.Id, other.Name);
        s.Sales.Add(byCard, s.Owner);

        var menu = (await ReportsOf(s).GetAsync(today, today, s.Owner, database.BranchId)).Menu.ToDictionary(m => m.Name);
        Assert.Equal((60m, MenuVerdict.Star), (menu[s.Product.Name].UnitMargin, menu[s.Product.Name].Verdict));
        Assert.Equal((50m, MenuVerdict.LowMargin), (menu["Agua"].UnitMargin, menu["Agua"].Verdict));
    }

    [Fact]
    public async Task AnExpense_IsStoredOnce_AndRemoved()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var expenses = new ExpenseService(new FixedStorage(s.Storage), database);
        var today = DateOnly.FromDateTime(BusinessClock.Today);
        var operation = Guid.NewGuid();
        var first = await expenses.AddAsync(operation, today, "Servicios", " Luz ", 1500.5m, s.Owner, database.BranchId);
        Assert.Equal(first.Id, (await expenses.AddAsync(operation, today, "Servicios", "Luz", 1500.5m, s.Owner, database.BranchId)).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => expenses.AddAsync(Guid.NewGuid(), today.AddDays(1), "Servicios", null, 1m, s.Owner, database.BranchId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => expenses.AddAsync(Guid.NewGuid(), today, "Inventada", null, 1m, s.Owner, database.BranchId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => expenses.AddAsync(Guid.NewGuid(), today, "Servicios", null, 1.005m, s.Owner, database.BranchId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => expenses.AddAsync(Guid.NewGuid(), today, "Servicios", null, 1m, s.Waiter, database.BranchId));

        Assert.Equal("Luz", Assert.Single(await expenses.GetAsync(today, today, s.Owner, database.BranchId)).Description);
        await expenses.RemoveAsync(first.Id, s.Owner, database.BranchId);
        Assert.Empty(await expenses.GetAsync(today, today, s.Owner, database.BranchId));
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("Pan; \"casero\"", "\"Pan; \"\"casero\"\"\"")]
    [InlineData(null, "")]
    public void ASpreadsheet_NeverRunsWhatSomeoneTyped(string? text, string expected) =>
        Assert.Equal(expected, ManagementReportService.CsvText(text));
}
