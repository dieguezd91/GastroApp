using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

/// <summary>Saving writes only what changed, and the database still ends up holding exactly the workspace.</summary>
public class IncrementalPersistenceTests
{
    [Fact]
    public async Task EditingAReloadedProduct_KeepsItsOptions()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var storage = await database.InitializeAsync();
        storage.Products.Add(new Product
        {
            Id = storage.GetNextProductId(), Name = "Con opciones", Price = 100m, IsActive = true,
            OptionGroups = [new ProductOptionGroup { Name = "Tamaño", Options = [new() { Name = "Chico" }, new() { Name = "Grande" }] }]
        });
        storage.SaveToFile();

        for (var edit = 1; edit <= 3; edit++)
        {
            var reloaded = database.Reload();
            var product = reloaded.Products.Single(p => p.Name == "Con opciones");
            Assert.Equal(["Chico", "Grande"], Assert.Single(product.OptionGroups).Options.Select(o => o.Name));
            product.Price += 1m;
            reloaded.SaveToFile();
        }
    }

    [Fact]
    public async Task Fingerprint_CoversEveryStoredColumnOfTheWorkspace()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        await using var db = database.CreateDbContext();
        var check = typeof(IncrementalPersistenceTests).GetMethod(nameof(AssertEveryColumnCounts), BindingFlags.Static | BindingFlags.NonPublic)!;
        var records = typeof(WorkspaceChanges).GetProperties()
            .Where(p => p.PropertyType.IsGenericType)
            .Select(p => db.Model.FindEntityType(p.PropertyType.GetGenericArguments()[0])!)
            .ToList();
        Assert.Equal(18, records.Count);

        var pending = new Queue<Microsoft.EntityFrameworkCore.Metadata.IEntityType>(records);
        while (pending.TryDequeue(out var type))
        {
            check.MakeGenericMethod(type.ClrType).Invoke(null, [db.Model]);
            foreach (var owned in WorkspaceFingerprint.OwnedCollections(type))
            {
                pending.Enqueue(owned.TargetEntityType);
            }
        }
    }

    private static void AssertEveryColumnCounts<T>(Microsoft.EntityFrameworkCore.Metadata.IModel model) where T : class, new()
    {
        var fingerprint = new WorkspaceFingerprint(model);
        var buffer = new FingerprintBuffer();
        var type = model.FindEntityType(typeof(T))!;
        foreach (var column in type.GetProperties().Where(p => !p.IsPrimaryKey() && p.Name is not ("BusinessId" or "BranchId")))
        {
            Assert.NotNull(column.PropertyInfo);
            var entity = new T();
            var before = fingerprint.Compute(entity, buffer);
            column.PropertyInfo.SetValue(entity, Different(column.ClrType, column.PropertyInfo.GetValue(entity)));
            Assert.True(before != fingerprint.Compute(entity, buffer), $"{typeof(T).Name}.{column.Name} no se compara.");
        }

        foreach (var collection in WorkspaceFingerprint.OwnedCollections(type))
        {
            var entity = new T();
            var children = Activator.CreateInstance(collection.PropertyInfo!.PropertyType)!;
            collection.PropertyInfo.SetValue(entity, children);
            var before = fingerprint.Compute(entity, buffer);
            ((System.Collections.IList)children).Add(Activator.CreateInstance(collection.TargetEntityType.ClrType));
            Assert.NotEqual(before, fingerprint.Compute(entity, buffer));
        }
    }

    private static object Different(Type type, object? current)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string)) return current + "x";
        if (type == typeof(bool)) return !(current as bool? ?? false);
        if (type == typeof(DateTime)) return (current as DateTime? ?? DateTime.UnixEpoch).AddTicks(1);
        if (type == typeof(DateOnly)) return (current as DateOnly? ?? DateOnly.MinValue).AddDays(1);
        if (type == typeof(Guid)) return Guid.NewGuid();
        if (type.IsEnum) return Enum.ToObject(type, Convert.ToInt32(current ?? 0) + 1);
        return Convert.ChangeType(Convert.ToDecimal(current ?? 0) + 1, type);
    }

    [Fact]
    public async Task EveryKindOfChange_IsStoredLikeACompleteRewrite_Sqlite() =>
        await AssertIncrementalMatchesCompleteRewrite(await WorkspaceTestDatabase.CreateSqliteAsync());

    [PostgresFact]
    public async Task EveryKindOfChange_IsStoredLikeACompleteRewrite_Postgres() =>
        await AssertIncrementalMatchesCompleteRewrite(await WorkspaceTestDatabase.CreatePostgresAsync());

    private static async Task AssertIncrementalMatchesCompleteRewrite(WorkspaceTestDatabase database)
    {
        await using var _ = database;
        var storage = await LoadDemoAsync(database);
        var original = Describe(storage);

        // A few rounds: each one starts from the state the previous incremental save left behind.
        for (var round = 0; round < 3; round++)
        {
            foreach (var change in ChangesOfEveryKind(storage, round))
            {
                change();
                storage.SaveToFile();
            }
        }

        var incremental = Describe(database.Reload());
        Assert.NotEqual(original, incremental);

        storage.StoredState = null;
        storage.SaveToFile();
        Assert.Equal(Describe(database.Reload()), incremental);
    }

    private static async Task<DataStorageService> LoadDemoAsync(WorkspaceTestDatabase database)
    {
        var initial = await database.InitializeAsync();
        var demo = DataStorageService.CreatePostgresBacked();
        DemoSeedBuilder.Populate(demo, initial.Users, DateTime.UtcNow);
        database.Bridge.ReplaceTenantWorkspace(demo, database.BusinessId, database.BranchId);
        var storage = database.Reload();
        Assert.NotEmpty(storage.Sales);
        Assert.NotEmpty(storage.Invoices);
        Assert.NotEmpty(storage.Recipes);
        return storage;
    }

    private static IEnumerable<Action> ChangesOfEveryKind(DataStorageService s, int round)
    {
        var now = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(round);
        var actor = s.Users.First(u => u.Role == UserRole.Owner);
        var terminal = Terminal.Create(s);
        Product product = null!;
        Ingredient ingredient = null!;

        // Catalog: additions, edits, nested children replaced, and removals.
        yield return () => (product, ingredient) = Terminal.AddProductWithRecipe(s, 1000m);
        yield return () => s.Users.Add(new User { Id = s.GetNextUserId(), Username = $"mozo{round}", PasswordHash = "h", PinHash = "p", Role = UserRole.Cashier });
        yield return () => s.Users.Last().DisplayName = "Otro nombre";
        yield return () => s.Users.RemoveAt(s.Users.Count - 1);
        yield return () =>
        {
            s.ProductCategories.Add(new ProductCategory { Id = s.GetNextProductCategoryId(), Name = $"Categoría {round}" });
            product.CategoryId = s.ProductCategories.Last().Id;
        };
        yield return () => s.ProductCategories.Last().Name = $"Renombrada {round}";
        // Released and removed in one save, and its name is reused by the new one.
        yield return () =>
        {
            var old = s.ProductCategories.Last();
            s.ProductCategories.Remove(old);
            s.ProductCategories.Add(new ProductCategory { Id = s.GetNextProductCategoryId(), Name = old.Name });
            product.CategoryId = s.ProductCategories.Last().Id;
        };
        yield return () =>
        {
            var (a, b) = (s.ProductCategories[^1], new ProductCategory { Id = s.GetNextProductCategoryId(), Name = $"Otra {round}" });
            s.ProductCategories.Add(b);
            s.SaveToFile();
            (a.Name, b.Name) = (b.Name, a.Name);
        };
        yield return () => product.OptionGroups =
        [
            new ProductOptionGroup { Name = "Tamaño", Options = [new ProductOptionItem { Name = "Chico" }, new ProductOptionItem { Name = "Grande", PriceDelta = 50m }] },
            new ProductOptionGroup { Name = "Extras", AllowMultiple = true, Options = [new ProductOptionItem { Name = "Queso", PriceDelta = 10m }] }
        ];
        yield return () => product.OptionGroups[0].Options[1].PriceDelta = 75m;
        yield return () => product.OptionGroups.RemoveAt(1);
        yield return () => s.Recipes.Add(new Recipe
        {
            Id = s.GetNextRecipeId(), Name = "Compuesta", Yield = 2,
            SubRecipes = [new RecipeSubRecipe { SubRecipeId = product.RecipeId!.Value, SubRecipeName = "Base", Quantity = 1m }]
        });
        yield return () => s.Recipes.Last().SubRecipes[0].Quantity = 3m;
        yield return () => s.Recipes.Last().SubRecipes.Clear();
        yield return () => s.Recipes.RemoveAt(s.Recipes.Count - 1);
        yield return () => s.Recipes.Single(r => r.Id == product.RecipeId).Ingredients[0].WastePercent = 5m;
        yield return () => s.Products.Where(p => p.Id != product.Id).ToList().ForEach(p => p.Price += 10m);

        // Purchasing: an invoice replaced by another, later removed.
        yield return () => s.Suppliers.Add(new Supplier { Id = s.GetNextSupplierId(), Name = $"Proveedor {round}", Cuit = $"3000000000{round}" });
        yield return () => s.Invoices.Add(NewInvoice(s, ingredient, now));
        yield return () =>
        {
            var replaced = s.Invoices.Last();
            replaced.Status = InvoiceStatus.Cancelled;
            replaced.CancellationReason = "Corrección";
            var replacement = NewInvoice(s, ingredient, now);
            replacement.ReplacesInvoiceId = replaced.Id;
            s.Invoices.Add(replacement);
        };
        yield return () => s.Invoices.Last().Items[0].UnitPrice = 77m;
        yield return () => s.Invoices.RemoveAt(s.Invoices.Count - 2);
        yield return () => s.Suppliers.Add(new Supplier { Id = s.GetNextSupplierId(), Name = "Sin uso", Cuit = string.Empty });
        yield return () => s.Suppliers.RemoveAt(s.Suppliers.Count - 1);

        // Sales and cash through the real services: sale, waste, cancellation, refund, reprint, count, close.
        yield return () =>
        {
            if (s.CurrentCashRegister?.IsOpen != true) s.OpenCashRegister(500m);
        };
        yield return () => terminal.Sales.Add(Terminal.NewCashSale(product), actor);
        yield return () => terminal.Sales.Cancel(s.Sales.Last().Id, "Error", actor);
        yield return () => terminal.Sales.Add(Terminal.NewCashSale(product), actor);
        yield return () => s.Sales.Last().ReceiptPrintCount++;
        yield return () => s.SaleRefunds.Add(new SaleRefund
        {
            Id = s.GetNextSaleRefundId(), SaleId = s.Sales.Last().Id, Date = now, UserId = actor.Id, Username = actor.Username, Reason = "Frío", Total = 10m,
            Lines = [new SaleRefundLine { SaleItemIndex = 0, Quantity = 1, Amount = 10m }], Payments = [new SaleRefundPayment { Amount = 10m }]
        });
        yield return () => terminal.Ingredients.RegisterWaste(ingredient.Id, 2m, WasteCategory.Otro, "Prueba", actor);
        yield return () => s.FiscalDocuments.Add(new FiscalDocument
        {
            Id = s.GetNextFiscalDocumentId(), SaleId = s.Sales.Last().Id, ClientOperationId = Guid.NewGuid(), TotalAmount = 100m, CreatedAtUtc = now
        });
        yield return () => s.FiscalDocuments.Last().Cae = $"7000{round}";
        yield return () => s.AddStockCount(new StockCount
        {
            Date = now, UserId = actor.Id, Username = actor.Username, AdjustedLineCount = 1,
            Lines = [new StockCountLine { IngredientId = ingredient.Id, IngredientName = ingredient.Name, Unit = "kg", ExpectedStock = 5m, CountedStock = 4m, Difference = -1m, Reason = "Conteo" }]
        });
        yield return () => s.BusinessSettings.TaxCondition = round % 2 == 0 ? TaxCondition.Monotributista : TaxCondition.ResponsableInscripto;
        yield return () =>
        {
            var register = s.CurrentCashRegister!;
            register.IsOpen = false;
            register.CloseDate = now;
            s.CashCounts.Add(new CashCount
            {
                CashRegisterId = register.Id, CountedAt = now, UserId = actor.Id, Username = actor.Username, CountedAmount = 100m,
                Lines = [new CashCountLine { Denomination = 100m, Quantity = 1, Subtotal = 100m }]
            });
            s.Summaries.Add(new DailySummary { Date = now, CashRegisterId = register.Id, SalesCount = 1, TopProduct = "x" });
        };
        yield return () => s.Summaries.Last().TotalSales = 123m;
        yield return () => s.CashCounts.Last().Lines[0].Quantity = 2;
        yield return () => s.OpenCashRegister(200m);
    }

    private static Invoice NewInvoice(DataStorageService s, Ingredient ingredient, DateTime date) => new()
    {
        Id = s.GetNextInvoiceId(), SupplierId = s.Suppliers.Last().Id, InvoiceNumber = "B-1", Date = date,
        Items = [new InvoiceItem { IngredientId = ingredient.Id, IngredientName = ingredient.Name, Quantity = 1m, Unit = "kg", UnitPrice = 50m }],
        OtherTaxes = [new InvoiceTax { Detail = "IIBB", Amount = 5m }]
    };

    // Everything users can see; database-generated ids are not part of it.
    private static string Describe(DataStorageService s) => Regex.Replace(JsonSerializer.Serialize(new
    {
        s.Users, s.ProductCategories, s.Ingredients, s.Suppliers, s.Recipes, s.Products, s.Invoices, s.CashRegisters, s.CurrentCashRegisterId,
        s.Sales, s.SaleRefunds, s.FiscalDocuments, s.CashMovements, s.CashCounts, s.Summaries, s.StockCounts, s.StockMovements, s.BusinessSettings
    }, new JsonSerializerOptions { WriteIndented = true }), "\"OptionGroupId\": \\d+", "\"OptionGroupId\": 0");

    [PostgresFact]
    public async Task Sale_DoesNotTouchHistoricalRows()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var storage = await LoadDemoAsync(database);
        var (product, ingredient) = Terminal.AddProductWithRecipe(storage, 1000m);
        if (storage.CurrentCashRegister?.IsOpen != true) storage.OpenCashRegister(0m);
        storage.SaveToFile();
        await using var db = database.CreateDbContext();
        var before = await RowVersionsAsync(db);

        Terminal.Create(storage).Sales.Add(Terminal.NewCashSale(product), storage.Users.First(u => u.Role == UserRole.Owner));

        var after = await RowVersionsAsync(db);
        var rewritten = before.Where(row => !after.Contains(row)).ToList();
        Assert.Equal($"Ingredients:{ingredient.Id}", Assert.Single(rewritten).Row);
        // Sale, item, payment, two consumption snapshots, stock movement, and cash movement.
        Assert.Equal(7, after.Count - before.Count);
    }

    private sealed record RowVersion(string Row, string Version);

    private static async Task<HashSet<RowVersion>> RowVersionsAsync(DbContext db)
    {
        var tables = db.Model.GetEntityTypes().Where(t => t.FindProperty("Id") != null).Select(t => t.GetTableName()).Distinct()
            .Select(t => $"""SELECT '{t}:' || "Id" AS "Row", xmin::text AS "Version" FROM "{t}" """);
        return (await db.Database.SqlQueryRaw<RowVersion>(string.Join(" UNION ALL ", tables)).ToListAsync()).ToHashSet();
    }

    [PostgresFact]
    public async Task Save_KeepsSequencesAheadOfAssignedIds()
    {
        await using var database = await WorkspaceTestDatabase.CreatePostgresAsync();
        var storage = await database.InitializeAsync();
        storage.ProductCategories.Add(new ProductCategory { Id = 50, Name = "Con Id asignado" });
        storage.SaveToFile();

        await using var db = database.CreateDbContext();
        var generated = new ProductCategory { BusinessId = database.BusinessId, Name = "Con Id generado" };
        db.Add(generated);
        await db.SaveChangesAsync();
        Assert.Equal(51, generated.Id);
    }

    private sealed class FailOnce : DbTransactionInterceptor, ISaveChangesInterceptor
    {
        public bool BeforeSaving { get; set; }
        public bool AfterCommit { get; set; }

        public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            if (!BeforeSaving) return result;
            BeforeSaving = false;
            throw new IOException("Conexión perdida al guardar.");
        }

        public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
        {
            if (!AfterCommit) return;
            AfterCommit = false;
            throw new IOException("Conexión perdida al confirmar.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaleWhoseSaveFailed_IsStoredExactlyOnceWhenRetried(bool failAfterCommit)
    {
        var failure = new FailOnce();
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync(failure);
        var storage = await database.InitializeAsync();
        // Only one unit: the retry must not be rejected for the stock its own first attempt took.
        var (product, ingredient) = Terminal.AddProductWithRecipe(storage, 1m);
        storage.OpenCashRegister(0m);
        storage.SaveToFile();
        var sales = Terminal.Create(storage).Sales;
        var sale = Terminal.NewCashSale(product);
        var retry = Terminal.NewCashSale(product);
        retry.ClientOperationId = sale.ClientOperationId;

        failure.BeforeSaving = !failAfterCommit;
        failure.AfterCommit = failAfterCommit;
        Assert.Throws<IOException>(() => sales.Add(sale, storage.Users.Single()));
        Assert.Equal(failAfterCommit ? 1 : 0, database.Reload().Sales.Count);

        sales.Add(retry, storage.Users.Single());

        var reloaded = database.Reload();
        Assert.Equal(sale.ClientOperationId, Assert.Single(reloaded.Sales).ClientOperationId);
        Assert.Single(reloaded.Sales[0].Items);
        Assert.Single(reloaded.CashMovements);
        Assert.Equal(0m, reloaded.Ingredients.Single(i => i.Id == ingredient.Id).CurrentStock);
    }

    [Fact]
    public async Task SaveFromOneBranch_DoesNotUndoCatalogChangesOfAnother()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var main = await database.InitializeAsync();
        await using (var db = database.CreateDbContext())
        {
            db.Branches.Add(new Branch { BusinessId = database.BusinessId, Code = "norte", Name = "Norte", IsActive = true });
            await db.SaveChangesAsync();
        }

        int siblingId;
        await using (var db = database.CreateDbContext())
        {
            siblingId = db.Branches.Single(b => b.Code == "norte").Id;
        }

        var sibling = database.Reload(siblingId);
        var productId = main.Products[0].Id;
        main.Products[0].Price = 999m;
        main.SaveToFile();
        sibling.OpenCashRegister(0m);
        sibling.SaveToFile();

        Assert.Equal(999m, database.Reload().Products.Single(p => p.Id == productId).Price);
    }
}
