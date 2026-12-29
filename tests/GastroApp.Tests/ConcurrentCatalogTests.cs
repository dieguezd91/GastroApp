using GastroApp.Models;
using GastroApp.Services;

namespace GastroApp.Tests;

/// <summary>Editing the catalog, settings and electronic documents from several terminals while others sell and read.</summary>
public class ConcurrentCatalogTests
{
    private const int Rounds = 30;

    private static Task Run(Action operate) => Task.Factory.StartNew(() =>
    {
        for (var i = 0; i < Rounds; i++) operate();
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void EditCatalog(DataStorageService storage, User actor)
    {
        var products = new ProductService(storage);
        var categories = new ProductCategoryService(storage);
        var suppliers = new SupplierService(storage);
        var recipes = new RecipeService(storage, new InvoiceService(storage));
        var settings = new BusinessSettingsService(storage, recipes);
        var suffix = Guid.NewGuid().ToString("N");

        var category = new ProductCategory { Name = $"Categoría {suffix}" };
        categories.Add(category);
        var recipe = new Recipe
        {
            Name = $"Receta {suffix}", Yield = 1,
            Ingredients = [new RecipeIngredient { IngredientId = storage.Ingredients[0].Id, Quantity = 1m, Unit = "kg" }]
        };
        recipes.Add(recipe);
        var kept = new Product { Name = $"Queda {suffix}", Price = 10m, IsActive = true, CategoryId = category.Id, RecipeId = recipe.Id };
        products.Add(kept);
        var removed = new Product { Name = $"Se borra {suffix}", Price = 10m, IsActive = true };
        products.Add(removed);
        products.Delete(removed.Id);
        products.ApplyBulkPriceUpdate(new BulkPriceUpdateRequest(10m, BulkPriceCategoryScope.SpecificCategory, category.Id), actor);

        var supplier = new Supplier { Name = $"Proveedor {suffix}", Cuit = "30-71234567-1", TaxCondition = TaxCondition.ResponsableInscripto };
        try { suppliers.Add(supplier); suppliers.Delete(supplier.Id); }
        catch (InvalidOperationException ex) when (ex.Message == "Ya existe un proveedor con ese CUIT.") { }
        settings.SetTaxCondition(TaxCondition.Monotributista, actor);
    }

    private static void ReadEverything(DataStorageService storage, User actor)
    {
        var terminal = Terminal.Create(storage);
        var invoices = new InvoiceService(storage);
        var recipes = new RecipeService(storage, invoices);
        foreach (var product in new ProductService(storage).GetAll())
        {
            _ = terminal.Sales.GetAvailability([], product);
        }
        foreach (var recipe in recipes.GetAll()) _ = recipes.GetCostDiagnostics(recipe);
        foreach (var category in new ProductCategoryService(storage).GetAll()) _ = category.Name;
        foreach (var supplier in new SupplierService(storage).GetAll()) _ = supplier.Name;
        foreach (var sale in terminal.Sales.GetAll()) _ = sale.Total;
        _ = terminal.Sales.GetTodayReport();
        _ = terminal.Sales.GetTopProduct();
        _ = terminal.Cash.GetCurrentPaymentSummary();
        _ = terminal.Cash.GetHistoryDetail(terminal.Cash.GetCurrent()!.Id, actor);
        _ = terminal.Ingredients.GetAllMovements();
        _ = terminal.Ingredients.GetStockAlerts();
        _ = new SaleHistoryService(storage).GetHistory(new SaleHistoryFilter(), actor);
        _ = new PurchasingIntelligenceService(storage, terminal.Ingredients, recipes).GetPriceIncreaseAlerts();
        _ = new BusinessSettingsService(storage, recipes).GetSetupChecklist();
    }

    [Fact]
    public async Task EditingAndReadingWhileSelling_NeitherFailsNorLosesChanges()
    {
        var storage = DataStorageService.CreatePostgresBacked();
        var actor = new User { Id = storage.GetNextUserId(), Username = "duenio", PasswordHash = "hash", Role = UserRole.Owner, IsActive = true };
        storage.Users.Add(actor);
        var (product, ingredient) = Terminal.AddProductWithRecipe(storage, 1_000_000m);
        storage.OpenCashRegister(0m);

        await RunAll(storage, actor, product);

        AssertNothingLost(storage, ingredient.CurrentStock);
    }

    [PostgresFact]
    public async Task EditingAndReadingWhileSelling_IsStoredCompletely()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var storage = await database.InitializeAsync();
        var (product, ingredient) = Terminal.AddProductWithRecipe(storage, 1_000_000m);
        storage.OpenCashRegister(0m);

        await RunAll(storage, storage.Users.Single(), product);

        var reloaded = database.Reload();
        AssertNothingLost(reloaded, reloaded.Ingredients.Single(i => i.Id == ingredient.Id).CurrentStock);
    }

    private static Task RunAll(DataStorageService storage, User actor, Product product)
    {
        var seller = Terminal.Create(storage);
        return Task.WhenAll(
            Run(() => EditCatalog(storage, actor)),
            Run(() => EditCatalog(storage, actor)),
            Run(() => seller.Sales.Add(Terminal.NewCashSale(product), actor)),
            Run(() => ReadEverything(storage, actor)),
            Run(() => ReadEverything(storage, actor)));
    }

    private static void AssertNothingLost(DataStorageService storage, decimal stock)
    {
        const int edits = 2 * Rounds;
        var kept = storage.Products.Where(p => p.Name.StartsWith("Queda ", StringComparison.Ordinal)).ToList();
        Assert.Equal(edits, kept.Count);
        Assert.All(kept, p => Assert.Equal(11m, p.Price));
        Assert.DoesNotContain(storage.Products, p => p.Name.StartsWith("Se borra ", StringComparison.Ordinal));
        Assert.Equal(edits, storage.ProductCategories.Count(c => c.Name.StartsWith("Categoría ", StringComparison.Ordinal)));
        Assert.Equal(edits, storage.Recipes.Count(r => r.Name.StartsWith("Receta ", StringComparison.Ordinal) && r.Name != "Receta de prueba"));
        Assert.DoesNotContain(storage.Suppliers, s => s.Name.StartsWith("Proveedor ", StringComparison.Ordinal));
        Assert.Equal(storage.Products.Count, storage.Products.Select(p => p.Id).Distinct().Count());
        Assert.Equal(Rounds, storage.Sales.Count);
        Assert.Equal(1_000_000m - Rounds, stock);
    }

    // ---- Electronic documents: ARCA answers when the test says so ----

    private sealed class HeldArcaClient : IArcaClient
    {
        private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => _calls;
        public Task Called => _called.Task;
        public void Answer() => _answer.SetResult();

        public async Task<ArcaAuthorizationOutcome> AuthorizeAsync(ArcaAuthorizationRequest request, Action<long>? sending = null, CancellationToken cancellationToken = default)
        {
            var number = Interlocked.Increment(ref _calls);
            _called.TrySetResult();
            await _answer.Task.WaitAsync(cancellationToken);
            return new ArcaAuthorizationOutcome(ArcaAuthorizationResultKind.Authorized, number, $"CAE{number}", DateTime.Today.AddDays(10), "qr", null);
        }
    }

    private static async Task<(WorkspaceTestDatabase Database, DataStorageService Storage, User Actor, Product Product, Sale Sale)> CreateSoldAsync()
    {
        var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var storage = await database.InitializeAsync();
        var actor = storage.Users.Single();
        var (product, _) = Terminal.AddProductWithRecipe(storage, 100m);
        storage.BusinessSettings.TaxCondition = TaxCondition.Monotributista;
        storage.BusinessSettings.Operational = new BusinessOperationalSettings { ArcaEmitterCuit = "20111111112", ArcaPointOfSale = 1 };
        storage.OpenCashRegister(0m);
        var sale = Terminal.NewCashSale(product);
        Terminal.Create(storage).Sales.Add(sale, actor);
        return (database, storage, actor, product, sale);
    }

    [Fact]
    public async Task TwoTerminalsInvoicingTheSameSale_SendItToArcaOnce()
    {
        var (database, storage, actor, _, sale) = await CreateSoldAsync();
        await using var _ = database;
        var arca = new HeldArcaClient();

        var first = new FiscalDocumentService(storage, arca).QueueOrEmitForSaleAsync(sale.Id, null, actor);
        await arca.Called;
        var second = new FiscalDocumentService(storage, arca).QueueOrEmitForSaleAsync(sale.Id, null, actor);
        var retry = new FiscalDocumentService(storage, arca).RetryPendingDocumentsAsync(actor);
        arca.Answer();
        var documents = await Task.WhenAll(first, second);
        await retry;

        Assert.Equal(1, arca.Calls);
        Assert.Same(documents[0], documents[1]);
        var stored = Assert.Single(database.Reload().FiscalDocuments);
        Assert.Equal((FiscalDocumentStatus.Authorized, "CAE1"), (stored.Status, stored.Cae));
    }

    [Fact]
    public async Task WhileArcaIsSlow_TheDocumentIsStoredAndTheOthersKeepSellingAndQueuing()
    {
        var (database, storage, actor, product, sale) = await CreateSoldAsync();
        await using var _ = database;
        var arca = new HeldArcaClient();
        var fiscal = new FiscalDocumentService(storage, arca);

        var emission = fiscal.QueueOrEmitForSaleAsync(sale.Id, null, actor);
        await arca.Called;

        Assert.Equal(FiscalDocumentStatus.Pending, Assert.Single(database.Reload().FiscalDocuments).Status);
        var other = Terminal.NewCashSale(product);
        Terminal.Create(storage).Sales.Add(other, actor);
        var queued = await fiscal.QueueOrEmitForSaleAsync(other.Id, null, actor, emitNow: false).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(FiscalDocumentStatus.Pending, queued.Status);

        arca.Answer();
        Assert.Equal(FiscalDocumentStatus.Authorized, (await emission).Status);
    }
}
