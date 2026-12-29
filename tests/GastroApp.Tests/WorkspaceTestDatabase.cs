using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace GastroApp.Tests;

/// <summary>Disposable migrated database with one business, its main branch, and its owner.</summary>
internal sealed class WorkspaceTestDatabase : IDbContextFactory<GastroDbContext>, IAsyncDisposable
{
    private readonly DbContextOptions<GastroDbContext> _options;
    private readonly SqliteConnection? _sqlite;

    public PostgresWorkspaceBridge Bridge { get; }
    public int BusinessId { get; private set; }
    public int BranchId { get; private set; }

    private WorkspaceTestDatabase(DbContextOptionsBuilder<GastroDbContext> options, SqliteConnection? sqlite)
    {
        _options = options.Options;
        _sqlite = sqlite;
        Bridge = new PostgresWorkspaceBridge(this);
    }

    public GastroDbContext CreateDbContext() => new(_options);

    public static Task<WorkspaceTestDatabase> CreatePostgresAsync(params IInterceptor[] interceptors)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ServerConnectionString)
        {
            Database = $"gastroapp_test_{Guid.NewGuid():N}"
        }.ConnectionString;
        return PrepareAsync(new(new DbContextOptionsBuilder<GastroDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.ExecutionStrategy(d => new OutageExecutionStrategy(d)))
            .AddInterceptors(interceptors), sqlite: null));
    }

    public static async Task<WorkspaceTestDatabase> CreateSqliteAsync(params IInterceptor[] interceptors)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        return await PrepareAsync(new(new DbContextOptionsBuilder<GastroDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .AddInterceptors(interceptors), connection));
    }

    private static async Task<WorkspaceTestDatabase> PrepareAsync(WorkspaceTestDatabase database)
    {
        await using (var db = database.CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        var tenants = new TenantService(database);
        var business = await tenants.CreateBusinessAsync("principal", "Casa central", cancellationToken: CancellationToken.None);
        database.BusinessId = business.Id;
        database.BranchId = (await tenants.GetBranchesAsync(business.Id)).Single().Id;
        await new TenantUserService(database).EnsureDefaultOwnerAsync(business.Id);
        return database;
    }

    public async Task<DataStorageService> InitializeAsync()
    {
        var storage = DataStorageService.CreatePostgresBacked();
        await Bridge.InitializeWorkspaceAsync(storage, BusinessId, BranchId);
        return storage;
    }

    public DataStorageService Reload(int? branchId = null)
    {
        var storage = DataStorageService.CreatePostgresBacked();
        Bridge.LoadTenantWorkspace(storage, BusinessId, branchId ?? BranchId);
        return storage;
    }

    public async ValueTask DisposeAsync()
    {
        if (_sqlite != null)
        {
            await _sqlite.DisposeAsync();
            return;
        }

        await using var db = CreateDbContext();
        await db.Database.EnsureDeletedAsync();
    }
}

/// <summary>Services of one circuit; circuits of a tenant share only the workspace.</summary>
internal sealed record Terminal(SaleService Sales, IngredientService Ingredients, CashRegisterService Cash)
{
    public static Terminal Create(DataStorageService storage)
    {
        var invoices = new InvoiceService(storage);
        var ingredients = new IngredientService(storage, invoices);
        var recipes = new RecipeService(storage, invoices);
        invoices.SetIngredientService(ingredients);
        invoices.SetRecipeService(recipes);
        var sales = new SaleService(storage);
        sales.SetRecipeService(recipes);
        sales.SetIngredientService(ingredients);
        return new Terminal(sales, ingredients, new CashRegisterService(storage, sales));
    }

    public static (Product Product, Ingredient Ingredient) AddProductWithRecipe(DataStorageService storage, decimal initialStock)
    {
        var ingredient = new Ingredient { Id = storage.GetNextIngredientId(), Name = "Insumo de prueba", Unit = "kg", IsActive = true, CurrentStock = initialStock };
        storage.Ingredients.Add(ingredient);
        var recipe = new Recipe
        {
            Id = storage.GetNextRecipeId(), Name = "Receta de prueba", Yield = 1,
            Ingredients = [new RecipeIngredient { IngredientId = ingredient.Id, Quantity = 1m, Unit = "kg" }]
        };
        storage.Recipes.Add(recipe);
        var product = new Product { Id = storage.GetNextProductId(), Name = "Producto de prueba", Price = 100m, IsActive = true, RecipeId = recipe.Id };
        storage.Products.Add(product);
        return (product, ingredient);
    }

    public static Sale NewCashSale(Product product) => new()
    {
        ClientOperationId = Guid.NewGuid(),
        Items = [new SaleItem { ProductId = product.Id, ProductName = product.Name, Price = product.Price, Quantity = 1 }],
        Payments = [new SalePayment { PaymentMethod = PaymentMethod.Cash, Amount = product.Price, ReceivedAmount = product.Price }]
    };
}
