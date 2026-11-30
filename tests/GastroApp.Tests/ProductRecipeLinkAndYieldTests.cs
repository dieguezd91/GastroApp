using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

public class ProductRecipeLinkAndYieldTests
{
    private static (DataStorageService Storage, ProductService Products, RecipeService Recipes, SaleService Sales, IngredientService Ingredients) CreateStack()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"gastro-test-{Guid.NewGuid():N}.json");
        var storage = new DataStorageService(tempFile);
        storage.Users.Clear();
        storage.Products.Clear();
        storage.ProductCategories.Clear();
        storage.Ingredients.Clear();
        storage.Recipes.Clear();
        storage.Suppliers.Clear();
        storage.Invoices.Clear();
        storage.Sales.Clear();
        storage.SaleRefunds.Clear();
        storage.CashRegisters.Clear();
        storage.CashMovements.Clear();
        storage.CashCounts.Clear();
        storage.Summaries.Clear();
        storage.StockMovements.Clear();
        storage.StockCounts.Clear();

        var users = new UserService(storage);
        users.Add(new User { Username = "owner", PasswordHash = "Clave123!", Role = UserRole.Owner });
        var products = new ProductService(storage);
        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        var recipes = new RecipeService(storage, invoices);
        var sales = new SaleService(storage);
        sales.SetRecipeService(recipes);
        sales.SetIngredientService(ingredients);
        new CashRegisterService(storage, sales).Open(100m);

        return (storage, products, recipes, sales, ingredients);
    }

    [Fact]
    public void ProductLinkedByRecipeId_SurvivesProductAndRecipeRename_ForCostingAvailabilityAndCheckout()
    {
        var (storage, products, recipes, sales, _) = CreateStack();
        var owner = storage.Users.Single();

        var flour = new Ingredient { Id = storage.GetNextIngredientId(), Name = "Harina 000", Unit = "kg", CurrentStock = 1.0m };
        storage.Ingredients.Add(flour);

        var recipe = new Recipe
        {
            Name = "Masa Medialunas",
            Yield = 12,
            Ingredients = [new RecipeIngredient { IngredientId = flour.Id, IngredientName = flour.Name, Quantity = 0.6m, Unit = "kg" }]
        };
        recipes.Add(recipe);
        // Simulate recipe cost of 120 / 12 = 10 per unit.
        recipe.TotalCost = 120m;
        recipe.UnitCost = 10m;

        var product = new Product
        {
            Name = "Medialuna",
            Price = 50m,
            Cost = 6m,
            RecipeId = recipe.Id,
            IsActive = true
        };
        products.Add(product);

        // Rename BOTH product and recipe so names no longer match at all.
        product.Name = "Medialuna Especial";
        products.Update(product);
        recipe.Name = "Masa Medialunas v2";
        recipes.Update(recipe);
        recipe.TotalCost = 120m;
        recipe.UnitCost = 10m;

        // Cost drift and sync still follow RecipeId.
        var drift = products.GetRecipeCostDrift(product);
        Assert.NotNull(drift);
        Assert.True(drift!.HasDrift);
        Assert.Equal(10m, drift.RecipeCost);
        products.SyncCostFromRecipe(product.Id, owner);
        Assert.Equal(10m, product.Cost);

        // Stock availability and deduction divide recipe quantity by Yield (0.6 kg / 12 = 0.05 kg per unit).
        // With 0.3 kg flour in stock -> 6 units available.
        flour.CurrentStock = 0.30m;
        var availability = sales.GetAvailability(Array.Empty<SaleItem>(), product);
        Assert.Equal(6, availability.MaxAdditionalUnits);

        var sale = new Sale
        {
            Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 2 }],
            Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = 100m, ReceivedAmount = 100m }]
        };
        sales.Add(sale, owner);

        // 2 units * (0.6 / 12) = 0.10 kg deducted -> 0.20 kg remaining.
        Assert.Equal(0.20m, flour.CurrentStock);
        Assert.Equal(0.10m, Assert.Single(sale.StockConsumption!).Quantity);
    }

    [Fact]
    public void ProductValidationAndRecipeDelete_ProtectRecipeIdIntegrity()
    {
        var (_, products, recipes, _, _) = CreateStack();

        var invalidAdd = Assert.Throws<ArgumentException>(() =>
            products.Add(new Product { Name = "Café", Price = 100m, RecipeId = 999 }));
        Assert.StartsWith("La receta seleccionada no existe.", invalidAdd.Message);

        var recipe = new Recipe { Name = "Base Café", Yield = 1 };
        recipes.Add(recipe);
        var product = new Product { Name = "Café Doble", Price = 150m, RecipeId = recipe.Id };
        products.Add(product);

        Assert.Single(products.GetAvailableRecipes());

        var deleteEx = Assert.Throws<InvalidOperationException>(() => recipes.Delete(recipe.Id));
        Assert.Equal("No se puede eliminar una receta asociada a productos; desvinculala primero.", deleteEx.Message);

        product.RecipeId = null;
        products.Update(product);
        recipes.Delete(recipe.Id);
        Assert.Empty(recipes.GetAll());
    }
}
