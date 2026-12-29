using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

/// <summary>What is prepared in advance: its ingredients leave the stock once, when it is prepared.</summary>
public partial class AccountServiceTests
{
    private static ProductionService ProductionOf(Setup s)
    {
        var accessor = new FixedStorage(s.Storage);
        return new ProductionService(accessor, s.Sales, new IngredientService(accessor), new PostgresOrderStore(s.Database));
    }

    private static DateOnly Day(int days = 0) => DateOnly.FromDateTime(new BusinessOperationalSettings().BusinessDayOf(BusinessClock.Now)).AddDays(days);
    private static User AddCook(Setup s)
    {
        var cook = new User { Id = s.Storage.GetNextUserId(), BusinessId = s.Database.BusinessId, Username = "cocina1", PasswordHash = "hash", Role = UserRole.Kitchen, IsActive = true };
        s.Storage.Users.Add(cook);
        s.Storage.SaveToFile();
        return cook;
    }

    [Fact]
    public async Task SomethingPreparedInAdvance_IsSoldFromItsOwnStock()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var (production, cook) = (ProductionOf(s), AddCook(s));
        var recipeId = s.Product.RecipeId!.Value;
        Assert.Throws<InvalidOperationException>(() => production.Plan(recipeId, 5m, Day(), null, Guid.NewGuid(), cook));
        Assert.Throws<UnauthorizedAccessException>(() => production.SetStocked(recipeId, true, cook));
        production.SetStocked(recipeId, true, s.Owner);
        var stock = s.Storage.Ingredients.Single(i => i.RecipeId == recipeId);
        await Assert.ThrowsAsync<OrderRejectedException>(() => s.Send(s.Round()));

        var operation = Guid.NewGuid();
        var order = production.Plan(recipeId, 5m, Day(), " Para la tarde ", operation, cook);
        Assert.Same(order, production.Plan(recipeId, 5m, Day(), null, operation, cook));
        Assert.Equal((Stock, 0m, "Para la tarde"), (s.Ingredient.CurrentStock, stock.CurrentStock, order.Notes));
        Assert.Equal(5m, Assert.Single(await production.GetStockedAsync(Day(), cook, database.BranchId)).Planned);

        // One of the five was spoiled.
        production.Finish(order.Id, 5m, 4m, cook);
        production.Finish(order.Id, 5m, 4m, cook);
        Assert.Throws<InvalidOperationException>(() => production.Finish(order.Id, 6m, 4m, cook));
        Assert.Equal((Stock - 5m, 4m), (s.Ingredient.CurrentStock, stock.CurrentStock));

        await s.Send(s.Round());
        Assert.Equal((Stock - 5m, 2m), (s.Ingredient.CurrentStock, stock.CurrentStock));
        var ingredients = new IngredientService(new FixedStorage(s.Storage));
        Assert.Equal(5m, ingredients.GetConsumption(s.Ingredient.Id, BusinessClock.Today, BusinessClock.Today));

        var reloaded = database.Reload();
        var stored = Assert.Single(reloaded.ProductionOrders);
        Assert.Equal((4m, "cocina1", Day()), (stored.Obtained, stored.FinishedBy, stored.Day));
        Assert.Equal(2m, reloaded.Ingredients.Single(i => i.RecipeId == recipeId).CurrentStock);
        Assert.Equal(2, reloaded.StockMovements.Count(m => m.ProductionOrderId == order.Id));
    }

    [Fact]
    public async Task UndoingAPreparation_ReturnsItsIngredients_UnlessItWasUsed()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var (production, cook) = (ProductionOf(s), AddCook(s));
        var recipeId = s.Product.RecipeId!.Value;
        production.SetStocked(recipeId, true, s.Owner);
        var stock = s.Storage.Ingredients.Single(i => i.RecipeId == recipeId);
        var operation = Guid.NewGuid();
        var order = production.Record(recipeId, 3m, 3m, operation, cook);
        Assert.Same(order, production.Record(recipeId, 3m, 3m, operation, cook));

        Assert.Throws<UnauthorizedAccessException>(() => production.Cancel(order.Id, cook));
        Assert.Throws<InvalidOperationException>(() => production.SetStocked(recipeId, false, s.Owner));
        production.Cancel(order.Id, s.Owner);
        production.Cancel(order.Id, s.Owner);
        Assert.Equal((Stock, 0m), (s.Ingredient.CurrentStock, stock.CurrentStock));
        Assert.Equal(0m, new IngredientService(new FixedStorage(s.Storage)).GetConsumption(s.Ingredient.Id, BusinessClock.Today, BusinessClock.Today));

        var used = production.Record(recipeId, 3m, 3m, Guid.NewGuid(), cook);
        await s.Send(s.Round(quantity: 1));
        Assert.Throws<InvalidOperationException>(() => production.Cancel(used.Id, s.Owner));
        Assert.Equal((Stock - 3m, 2m), (s.Ingredient.CurrentStock, stock.CurrentStock));

        var pending = production.Plan(recipeId, 1m, Day(1), null, Guid.NewGuid(), cook);
        production.Cancel(pending.Id, cook);
        Assert.Throws<InvalidOperationException>(() => production.Finish(pending.Id, 1m, 1m, cook));
    }

    [Fact]
    public async Task ARecipeThatUsesAPreparation_TakesItsPortions()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var production = ProductionOf(s);
        var recipes = new RecipeService(new FixedStorage(s.Storage));
        var dough = new Recipe { Name = "Masa", Yield = 10, WastePercent = 20m,
            Ingredients = [new RecipeIngredient { IngredientId = s.Ingredient.Id, IngredientName = s.Ingredient.Name, Quantity = 4m, Unit = s.Ingredient.Unit }] };
        recipes.Add(dough);
        var pizza = new Recipe { Name = "Pizza", Yield = 1, SubRecipes = [new RecipeSubRecipe { SubRecipeId = dough.Id, Quantity = 2m }] };
        recipes.Add(pizza);
        s.Product.RecipeId = pizza.Id;
        production.SetStocked(dough.Id, true, s.Owner);
        var stock = s.Storage.Ingredients.Single(i => i.RecipeId == dough.Id);
        Assert.Throws<InvalidOperationException>(() => recipes.Delete(dough.Id));
        Assert.Throws<InvalidOperationException>(() => new IngredientService(new FixedStorage(s.Storage)).Update(
            new Ingredient { Id = stock.Id, Name = stock.Name, Unit = stock.Unit, IsActive = false }));
        Assert.Throws<InvalidOperationException>(() => new IngredientService(new FixedStorage(s.Storage)).Delete(stock.Id));

        // Eight portions come out of each batch of four units.
        production.Record(dough.Id, 8m, 8m, Guid.NewGuid(), s.Owner);
        Assert.Equal((Stock - 4m, 8m), (s.Ingredient.CurrentStock, stock.CurrentStock));
        await s.Send(s.Round(quantity: 1));
        Assert.Equal((Stock - 4m, 6m), (s.Ingredient.CurrentStock, stock.CurrentStock));

        // Without stock of its own, the recipe takes the ingredients again.
        new IngredientService(new FixedStorage(s.Storage)).AdjustStock(stock.Id, 0m, "prueba", s.Owner);
        production.SetStocked(dough.Id, false, s.Owner);
        await s.Send(s.Round(quantity: 1));
        Assert.Equal((Stock - 5m, 0m), (s.Ingredient.CurrentStock, stock.CurrentStock));
        production.SetStocked(dough.Id, true, s.Owner);
        Assert.Single(s.Storage.Ingredients, i => i.RecipeId == dough.Id);
    }

    [Fact]
    public async Task OrdersForAnotherDay_AskForWhatIsMissing()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var s = await PrepareAsync(database);
        var production = ProductionOf(s);
        var takeaway = TakeawayOf(s);
        var recipeId = s.Product.RecipeId!.Value;
        production.SetStocked(recipeId, true, s.Owner);
        s.Storage.Ingredients.Single(i => i.RecipeId == recipeId).MinStock = 1m;
        await takeaway.SubmitAsync(s.Round(quantity: 6), InDays(2), s.Owner, database.BranchId);
        await takeaway.SubmitAsync(s.Round(quantity: 9), InDays(5), s.Owner, database.BranchId);
        production.Record(recipeId, 2m, 2m, Guid.NewGuid(), s.Owner);
        production.Plan(recipeId, 3m, Day(1), null, Guid.NewGuid(), s.Owner);

        async Task<StockedRecipe> Until(int days) => Assert.Single(await production.GetStockedAsync(Day(days), s.Owner, database.BranchId));
        Assert.Equal((0m, 0m, 0m), ((await Until(0)).Ordered, (await Until(0)).Planned, (await Until(0)).Missing));
        Assert.Equal((6m, 3m, 2m), ((await Until(2)).Ordered, (await Until(2)).Planned, (await Until(2)).Missing));
        Assert.Equal(11m, (await Until(5)).Missing);
        Assert.True(Assert.Single(production.GetIngredients(recipeId, 1000m, s.Owner)).IsShort);
    }
}
