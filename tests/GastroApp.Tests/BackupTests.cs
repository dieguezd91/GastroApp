using System.IO.Compression;
using System.Text.Json;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Tests;

/// <summary>Going back after a mistake, and taking the data away.</summary>
public partial class AccountServiceTests
{
    private static BackupService BackupsOf(Setup s) => new(new FixedStorage(s.Storage), s.Database.Bridge, s.Database);

    [PostgresFact]
    public async Task ABackup_BringsBackEverything_AfterAReset()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var s = await PrepareAsync(database);
        var backups = BackupsOf(s);
        new ProductService(s.Storage).Add(new Product { Name = "Con opciones", Price = 0.1m, Description = "Ñandú \"asado\"", OptionGroups = [new() { Name = "Punto", Options = [new() { Name = "Jugoso", PriceDelta = 1.25m }] }] });
        await s.Send(s.Round());
        await s.ChargeAllAsync();
        s.Sales.Add(CounterSale(s, 2, (PaymentMethod.Cash, 200m)), s.Owner);
        var refunded = s.Storage.Sales.Last();
        s.Sales.Refund(refunded.Id, "prueba", [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Disposition = RefundDisposition.Restock }],
            [new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 100m }], s.Owner);
        await new ExpenseService(new FixedStorage(s.Storage), database).AddAsync(Guid.NewGuid(), DateOnly.FromDateTime(BusinessClock.Today), "Alquiler", null, 70.5m, s.Owner, database.BranchId);
        await s.Send(s.Round("Mesa 8"));
        s.Storage.BusinessSettings.Operational!.CommercialName = "La Esquina";
        s.Storage.SaveToFile();
        var before = await ContentAsync(database);
        var (cash, stock, maxSale) = (s.Cash, s.Storage.Ingredients.Single(i => i.Id == s.Ingredient.Id).CurrentStock, s.Storage.Sales.Max(x => x.Id));

        await AssertCopiesEveryRowAsync(database, before);

        s.Storage.ResetAll(s.Owner);
        Assert.Empty(s.Storage.Sales);
        var copy = Assert.Single(backups.GetAll(s.Owner));
        Assert.Equal((BackupReason.BeforeReset, 2), (copy.Reason, copy.Sales));
        Assert.Throws<UnauthorizedAccessException>(() => backups.Restore(copy.Id, s.Waiter));
        // The identifiers of the copy are not given to anybody else in the meantime.
        Assert.True(database.Bridge.ReadGlobalMaxIds()["Sales"] >= maxSale);
        s.Storage.Products.Add(new Product { Id = s.Storage.GetNextProductId(), Name = "Después del reinicio", Price = 1m });
        s.Storage.SaveToFile();

        backups.Restore(copy.Id, s.Owner);

        Assert.Equal(before, await ContentAsync(database));
        Assert.DoesNotContain(s.Storage.Products, p => p.Name == "Después del reinicio");
        Assert.Equal((cash, stock, "La Esquina"), (s.Cash, s.Storage.Ingredients.Single(i => i.Id == s.Ingredient.Id).CurrentStock, s.Storage.BusinessSettings.Operational!.CommercialName));
        Assert.Equal(["4", "Mesa 8"], (await s.SalonAsync()).Accounts.Where(a => a.Account.ClosedAtUtc == null).Select(a => a.Account.Name));
        Assert.Equal([BackupReason.BeforeRestore, BackupReason.BeforeReset], backups.GetAll(s.Owner).Select(b => b.Reason));

        // The business keeps working, in memory and after a restart.
        var sale = Terminal.NewCashSale(s.Storage.Products.Single(p => p.Id == s.Product.Id));
        s.Sales.Add(sale, s.Owner);
        await s.Send(s.Round("Mesa 9"));
        Assert.Equal(s.Storage.Sales.Select(x => (x.Id, x.Total)), database.Reload().Sales.Select(x => (x.Id, x.Total)));

        for (var i = 0; i < WorkspaceBackup.MaxPerBusiness + 2; i++) backups.Create(s.Owner);
        Assert.Equal(WorkspaceBackup.MaxPerBusiness, backups.GetAll(s.Owner).Count);
        Assert.Throws<InvalidOperationException>(() => backups.Restore(copy.Id, s.Owner));
    }

    [PostgresFact]
    public async Task ABackup_BelongsToItsBusiness()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var s = await PrepareAsync(database);
        var other = await new TenantService(database).CreateBusinessAsync("vecino", "Vecino", cancellationToken: CancellationToken.None);
        await using (var db = database.CreateDbContext())
        {
            db.Products.Add(new Product { BusinessId = other.Id, Name = "Del vecino", Price = 1m });
            await db.SaveChangesAsync();
        }
        database.Bridge.CreateBackup(other.Id, "vecino");
        var foreign = database.Bridge.GetBackups(other.Id).Single();

        Assert.Empty(BackupsOf(s).GetAll(s.Owner));
        Assert.Throws<InvalidOperationException>(() => BackupsOf(s).Restore(foreign.Id, s.Owner));
        s.Storage.ResetAll(s.Owner);
        BackupsOf(s).Restore(BackupsOf(s).GetAll(s.Owner).Single().Id, s.Owner);
        await using (var db = database.CreateDbContext())
            Assert.Equal(1, await db.Products.CountAsync(p => p.BusinessId == other.Id));
    }

    [Fact]
    public async Task TheExport_HasOneSpreadsheetOfEachKind()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        s.Product.Name = "=Milanesa; \"napo\"";
        s.Sales.Add(CounterSale(s, 2, (PaymentMethod.Cash, 200m)), s.Owner);
        s.Storage.AccountPayments.Add(new AccountPayment { Id = 1, AccountId = 7, PaymentMethod = PaymentMethod.CreditCard, Amount = 80m, Date = BusinessClock.Now, Username = "ana" });

        using var zip = new ZipArchive(new MemoryStream(await BackupsOf(s).ExportAsync(s.Owner, database.BranchId)));
        string Read(string name)
        {
            using var reader = new StreamReader(zip.GetEntry(name + ".csv")!.Open());
            return reader.ReadToEnd();
        }

        Assert.Equal(16, zip.Entries.Count);
        Assert.Contains("\"'=Milanesa; \"\"napo\"\"\";;2;100;200", Read("ventas-productos"));
        Assert.Contains("Efectivo;200;0", Read("ventas-pagos"));
        Assert.Contains("Tarjeta de crédito;80;0;Pendiente;", Read("pagos-a-cuenta"));
        Assert.All(zip.Entries, e => Assert.DoesNotContain(s.Owner.PasswordHash, Read(e.Name[..^4])));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => BackupsOf(s).ExportAsync(s.Waiter, database.BranchId));
    }

    // With a single business in the database, a table with fewer rows in the copy would lose them.
    private static async Task AssertCopiesEveryRowAsync(WorkspaceTestDatabase database, string content)
    {
        using var copy = JsonDocument.Parse(content);
        await using var db = database.CreateDbContext();
        foreach (var table in copy.RootElement.EnumerateObject().Where(t => t.Value.ValueKind == JsonValueKind.Array))
            Assert.Equal((table.Name, await db.Database.SqlQueryRaw<int>($"SELECT COUNT(*)::int AS \"Value\" FROM \"{table.Name}\"").SingleAsync()), (table.Name, table.Value.GetArrayLength()));
        foreach (var filled in new[] { "Sales", "SaleStockConsumptions", "OrderLines", "ProductOptionItems", "RecipeIngredients", "SaleRefundPayments", "Expenses", "Users" })
            Assert.True(copy.RootElement.GetProperty(filled).GetArrayLength() > 0, filled);
    }

    // Every row of every table of the business, as the backup stores it.
    private static async Task<string> ContentAsync(WorkspaceTestDatabase database)
    {
        await using var db = database.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync();
        using var reader = new StreamReader(new GZipStream(new MemoryStream(TenantSnapshot.Capture(db, database.BusinessId)), CompressionMode.Decompress));
        return await reader.ReadToEndAsync();
    }
}
