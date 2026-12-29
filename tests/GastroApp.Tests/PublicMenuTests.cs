using GastroApp.Models;
using GastroApp.Services;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Tests;

/// <summary>What anyone can read with the QR code.</summary>
public partial class AccountServiceTests
{
    [Fact]
    public async Task ThePublicMenu_ShowsWhatIsSoldNow_OnlyWhilePublished()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        await using (var db = database.CreateDbContext())
            await db.Businesses.ExecuteUpdateAsync(set => set.SetProperty(b => b.SubscriptionStatus, SubscriptionStatus.Active));
        var accessor = new FixedStorage(s.Storage);
        var menus = new PublicMenuService(database, accessor);
        var products = new ProductService(accessor);
        s.Storage.Products.RemoveAll(p => p != s.Product);
        products.Add(new Product { Name = "Consumo interno", Price = 1m, HiddenFromMenu = true });
        products.Add(new Product { Name = "Viejo", Price = 1m, IsActive = false });
        products.Add(new Product
        {
            Name = "Agua", Price = 50m, Description = "  Sin gas  ",
            OptionGroups = [new() { Name = "Tamaño", Options = [new() { Name = "Grande", PriceDelta = 20m, SortOrder = 1 }, new() { Name = "Chica" }, new() { Name = "Gigante", IsActive = false }] }]
        });

        Assert.Null(await menus.GetCodeAsync(s.Owner, database.BranchId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => menus.PublishAsync(s.Waiter, database.BranchId));
        var code = await menus.PublishAsync(s.Owner, database.BranchId);
        Assert.Equal(code, await menus.GetCodeAsync(s.Owner, database.BranchId));

        var items = (await menus.FindAsync(code))!.Sections.SelectMany(x => x.Items).ToList();
        Assert.Equal(new[] { "Agua", s.Product.Name }.Order(), items.Select(i => i.Name).Order());
        var water = items.Single(i => i.Name == "Agua");
        Assert.Equal(("Sin gas", 50m, true), (water.Description, water.Price, water.IsAvailable));
        Assert.Equal([("Chica", 0m), ("Grande", 20m)], water.Options.Single().Items);
        Assert.Equal("Sin gas", database.Reload().Products.Single(p => p.Name == "Agua").Description);

        s.Ingredient.CurrentStock = 0m;
        Assert.False((await menus.FindAsync(code))!.Sections.SelectMany(x => x.Items).Single(i => i.Name == s.Product.Name).IsAvailable);

        // A new address replaces the previous one, and neither works without an active plan.
        var next = await menus.PublishAsync(s.Owner, database.BranchId);
        Assert.Null(await menus.FindAsync(code));
        Assert.NotNull(await menus.FindAsync(next));
        await using (var db = database.CreateDbContext())
            await db.Businesses.ExecuteUpdateAsync(set => set.SetProperty(b => b.SubscriptionStatus, SubscriptionStatus.Suspended));
        Assert.Null(await menus.FindAsync(next));
        await menus.UnpublishAsync(s.Owner, database.BranchId);
        Assert.Null(await menus.GetCodeAsync(s.Owner, database.BranchId));
        Assert.Null(await menus.FindAsync(null));
    }
}
