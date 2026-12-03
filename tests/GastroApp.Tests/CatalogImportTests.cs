using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class CatalogImportTests
{
    private sealed class SqliteDbContextFactory : IDbContextFactory<GastroDbContext>
    {
        private readonly DbContextOptions<GastroDbContext> _options;

        public SqliteDbContextFactory(DbContextOptions<GastroDbContext> options)
        {
            _options = options;
        }

        public GastroDbContext CreateDbContext() => new(_options);
    }

    private static async Task<(SqliteConnection Connection, IDbContextFactory<GastroDbContext> Factory)> CreateMigratedFactoryAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<GastroDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        IDbContextFactory<GastroDbContext> factory = new SqliteDbContextFactory(options);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        return (connection, factory);
    }

    private static (
        AuthService Auth,
        PlanAccessService PlanAccess,
        IngredientService Ingredients,
        SupplierService Suppliers,
        ProductCategoryService Categories,
        ProductService Products,
        CatalogImportService Importer) BuildCircuit(
        DataStorageService legacyStorage,
        IAuthSessionStore sessionStore,
        TenantWorkspaceRegistry registry)
    {
        var auth = new AuthService(legacyStorage, sessionStore);
        var planAccess = new PlanAccessService(auth);
        var accessor = new TenantStorageAccessor(auth, legacyStorage, registry, planAccess);
        var ingredients = new IngredientService(accessor);
        var suppliers = new SupplierService(accessor);
        var categories = new ProductCategoryService(accessor);
        var products = new ProductService(accessor);
        var importer = new CatalogImportService(accessor, ingredients, suppliers, categories, products);
        return (auth, planAccess, ingredients, suppliers, categories, products, importer);
    }

    [Fact]
    public void CsvParser_HandlesBom_SemicolonAndComma_QuotedValues_NormalizedHeaders_AndLimits()
    {
        var csv = "\uFEFFNombre;\"Precio, Venta\";Condición IVA\r\n" +
                  "\"Café; \"\"Especial\"\"\";19900,50;Responsable Inscripto\r\n" +
                  "\r\n" +
                  "Medialuna;1200;Monotributista\r\n";

        var table = CsvParser.Parse(csv);
        Assert.Equal(';', table.Delimiter);
        Assert.Equal(["nombre", "precio_venta", "condicion_iva"], table.Headers);
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal("Café; \"Especial\"", table.Rows[0].Get("nombre"));
        Assert.Equal("19900,50", table.Rows[0].Get("precio_venta"));

        // Unclosed quote throws cleanly.
        Assert.Throws<InvalidOperationException>(() => CsvParser.Parse("nombre;precio\n\"Sin cerrar;100"));

        // Exceeding MaxDataRows throws cleanly.
        var tooManyRows = "nombre\n" + string.Join('\n', Enumerable.Range(1, CsvParser.MaxDataRows + 1).Select(i => $"Item {i}"));
        Assert.Throws<InvalidOperationException>(() => CsvParser.Parse(tooManyRows));
    }

    [Fact]
    public async Task CatalogImportService_ImportsIngredientsSuppliersAndProducts_RespectingInvariantsRbacAndTenants()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenants = new TenantService(factory);
        var tenantUsers = new TenantUserService(factory);
        var registration = new TenantRegistrationService(factory);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var bridge = new PostgresWorkspaceBridge(factory);
        var registry = new TenantWorkspaceRegistry(bridge);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        var regA = await registration.RegisterBusinessAsync("Café A", "cafe-import-a", "dueno_a", "Secreta123");
        var regB = await registration.RegisterBusinessAsync("Café B", "cafe-import-b", "dueno_b", "Secreta123");
        await tenantUsers.CreateUserAsync(regA.Business.Id, "caja_a", "Secreta123", UserRole.Cashier, "Cajero", regA.MainBranch.Id, actor: regA.Owner);

        var circuitA = BuildCircuit(legacyStorage, sessionStore, registry);
        Assert.True(circuitA.Auth.Login("cafe-import-a", "dueno_a", "Secreta123"));
        var ownerA = circuitA.Auth.CurrentUser!;

        // 1. Ingredients: unit alias normalization + zero initial stock + unit-change lock after stock adjustment.
        var ingredientsCsv = "\uFEFFnombre;unidad;stock_minimo\r\nHarina 000;kilo;10,5\r\nEsencia;cc;100\r\nHuevos;u;30\r\n";
        var ingPreview = circuitA.Importer.Preview(CatalogImportKind.Ingredients, ingredientsCsv);
        Assert.Equal(3, ingPreview.CreateCount);
        Assert.Equal(0, ingPreview.ErrorCount);

        var ingExec = circuitA.Importer.Execute(CatalogImportKind.Ingredients, ingredientsCsv, DuplicateImportPolicy.Skip, ownerA);
        Assert.Equal(3, ingExec.CreatedCount);
        var harina = circuitA.Ingredients.GetAll().Single(i => i.Name == "Harina 000");
        Assert.Equal("kg", harina.Unit);
        Assert.Equal(10.5m, harina.MinStock);
        Assert.Equal(0m, harina.CurrentStock);
        Assert.Equal("ml", circuitA.Ingredients.GetAll().Single(i => i.Name == "Esencia").Unit);
        Assert.Equal("unidad", circuitA.Ingredients.GetAll().Single(i => i.Name == "Huevos").Unit);

        // Add stock movement to Harina, then verify Update cannot change its unit from kg to gr.
        circuitA.Ingredients.AdjustStock(harina.Id, 5m, "Conteo inicial", ownerA);
        var unitChangeCsv = "nombre;unidad;stock_minimo\r\nHarina 000;gr;15\r\nEsencia;ml;250\r\n";
        var ingUpdate = circuitA.Importer.Execute(CatalogImportKind.Ingredients, unitChangeCsv, DuplicateImportPolicy.Update, ownerA);
        Assert.Equal(1, ingUpdate.UpdatedCount);
        Assert.Equal(1, ingUpdate.ErrorCount);
        Assert.Equal("kg", circuitA.Ingredients.GetById(harina.Id)!.Unit);
        Assert.Equal(250m, circuitA.Ingredients.GetAll().Single(i => i.Name == "Esencia").MinStock);

        // 2. Suppliers: CUIT + IVA validation, invalid rows skipped cleanly without blocking valid ones.
        var suppliersCsv = "nombre,cuit,condicion_iva\nMolino Sur,30-71234567-1,RI\nProveedor Malo,123,Monotributo\n";
        var supExec = circuitA.Importer.Execute(CatalogImportKind.Suppliers, suppliersCsv, DuplicateImportPolicy.Skip, ownerA);
        Assert.Equal(1, supExec.CreatedCount);
        Assert.Equal(1, supExec.ErrorCount);
        Assert.Equal("30712345671", circuitA.Suppliers.GetAll().Single().Cuit);

        // Skip vs Update on duplicate CUIT.
        var supUpdateCsv = "nombre,cuit,condicion_iva\nMolino del Sur SRL,30712345671,Monotributo\n";
        Assert.Equal(1, circuitA.Importer.Execute(CatalogImportKind.Suppliers, supUpdateCsv, DuplicateImportPolicy.Skip, ownerA).SkippedCount);
        Assert.Equal(1, circuitA.Importer.Execute(CatalogImportKind.Suppliers, supUpdateCsv, DuplicateImportPolicy.Update, ownerA).UpdatedCount);
        Assert.Equal("Molino del Sur SRL", circuitA.Suppliers.GetAll().Single().Name);
        Assert.Equal(TaxCondition.Monotributista, circuitA.Suppliers.GetAll().Single().TaxCondition);

        // 3. Products: auto-creates categories once, comma/dot decimals, Skip vs Update.
        var productsCsv = "\uFEFFnombre;precio;costo;categoria;activo\r\n" +
                          "Medialuna;1200,50;400,25;Panadería;si\r\n" +
                          "Vigilante;1100;350;panadería;si\r\n" +
                          "Gratis;0;100;Panadería;si\r\n";
        var prodExec = circuitA.Importer.Execute(CatalogImportKind.Products, productsCsv, DuplicateImportPolicy.Skip, ownerA);
        Assert.Equal(2, prodExec.CreatedCount);
        Assert.Equal(1, prodExec.CategoriesCreatedCount);
        Assert.Equal(1, prodExec.ErrorCount);
        Assert.Single(circuitA.Categories.GetAll());
        Assert.Equal(1200.50m, circuitA.Products.GetAll().Single(p => p.Name == "Medialuna").Price);
        Assert.Equal(21m, circuitA.Products.GetAll().Single(p => p.Name == "Medialuna").VatRate);

        // The CSV has no IVA or option columns: updating a product keeps the rate and options it already has.
        var medialuna = circuitA.Products.GetAll().Single(p => p.Name == "Medialuna");
        circuitA.Products.Update(new Product
        {
            Id = medialuna.Id, Name = medialuna.Name, Price = medialuna.Price, Cost = medialuna.Cost,
            CategoryId = medialuna.CategoryId, IsActive = medialuna.IsActive, VatRate = 10.5m,
            OptionGroups =
            [
                new ProductOptionGroup
                {
                    Name = "Relleno", IsRequired = true, MaxSelections = 1,
                    Options = [new ProductOptionItem { Name = "Dulce de leche", PriceDelta = 200m, IsActive = true }]
                }
            ]
        });

        var prodUpdateCsv = "nombre,precio,costo,categoria,activo\nMedialuna,1500.00,,Panadería,no\n";
        var prodUpdate = circuitA.Importer.Execute(CatalogImportKind.Products, prodUpdateCsv, DuplicateImportPolicy.Update, ownerA);
        Assert.Equal(1, prodUpdate.UpdatedCount);
        var updatedMedialuna = circuitA.Products.GetAll().Single(p => p.Name == "Medialuna");
        Assert.Equal(1500m, updatedMedialuna.Price);
        Assert.False(updatedMedialuna.IsActive);
        Assert.Equal(10.5m, updatedMedialuna.VatRate);
        var keptGroup = Assert.Single(updatedMedialuna.OptionGroups);
        Assert.Equal("Relleno", keptGroup.Name);
        Assert.True(keptGroup.IsRequired);
        var keptOption = Assert.Single(keptGroup.Options);
        Assert.Equal("Dulce de leche", keptOption.Name);
        Assert.Equal(200m, keptOption.PriceDelta);

        // 4. Tenant B remains completely isolated.
        var circuitB = BuildCircuit(legacyStorage, sessionStore, registry);
        Assert.True(circuitB.Auth.Login("cafe-import-b", "dueno_b", "Secreta123"));
        Assert.Empty(circuitB.Ingredients.GetAll());
        Assert.Empty(circuitB.Suppliers.GetAll());
        Assert.Empty(circuitB.Products.GetAll());

        // 5. Cashier role denied.
        var cashierCircuit = BuildCircuit(legacyStorage, sessionStore, registry);
        Assert.True(cashierCircuit.Auth.Login("cafe-import-a", "caja_a", "Secreta123"));
        Assert.Throws<UnauthorizedAccessException>(() =>
            cashierCircuit.Importer.Execute(CatalogImportKind.Products, "nombre,precio\nTest,100\n", DuplicateImportPolicy.Skip, cashierCircuit.Auth.CurrentUser));

        // 6. Expired trial blocks Preview and Execute.
        await tenants.UpdatePlanAsync(regA.Business.Id, PlanTier.Recetas, SubscriptionStatus.Trial, DateTime.UtcNow.AddMinutes(-1));
        circuitA.Auth.RefreshContext();
        Assert.Throws<PlanAccessDeniedException>(() => circuitA.Importer.Preview(CatalogImportKind.Products, "nombre,precio\nTest,100\n"));
    }
}
