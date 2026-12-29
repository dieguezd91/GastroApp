using System.Globalization;
using GastroApp.Models;

namespace GastroApp.Services;

public enum CatalogImportKind
{
    Ingredients = 1,
    Suppliers = 2,
    Products = 3
}

public enum DuplicateImportPolicy
{
    Skip = 0,
    Update = 1
}

public enum CatalogImportRowAction
{
    Create = 0,
    Update = 1,
    Skip = 2,
    Error = 3
}

public sealed record CatalogImportRowPreview(
    int LineNumber,
    string PrimaryKey,
    string Summary,
    CatalogImportRowAction Action,
    string? Message);

public sealed record CatalogImportPreviewResult(
    CatalogImportKind Kind,
    char Delimiter,
    IReadOnlyList<CatalogImportRowPreview> Rows,
    int CreateCount,
    int UpdateCount,
    int SkipCount,
    int ErrorCount);

public sealed record CatalogImportExecutionResult(
    int CreatedCount,
    int UpdatedCount,
    int SkippedCount,
    int ErrorCount,
    int CategoriesCreatedCount,
    IReadOnlyList<CatalogImportRowPreview> RowErrors);

/// <summary>Imports ingredients, suppliers, and products from CSV spreadsheets reusing domain validations and invariants.</summary>
public class CatalogImportService
{
    private readonly ITenantStorageAccessor _storageAccessor;
    private readonly IngredientService _ingredientService;
    private readonly SupplierService _supplierService;
    private readonly ProductCategoryService _categoryService;
    private readonly ProductService _productService;

    public CatalogImportService(
        ITenantStorageAccessor storageAccessor,
        IngredientService ingredientService,
        SupplierService supplierService,
        ProductCategoryService categoryService,
        ProductService productService)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        ArgumentNullException.ThrowIfNull(ingredientService);
        ArgumentNullException.ThrowIfNull(supplierService);
        ArgumentNullException.ThrowIfNull(categoryService);
        ArgumentNullException.ThrowIfNull(productService);

        _storageAccessor = storageAccessor;
        _ingredientService = ingredientService;
        _supplierService = supplierService;
        _categoryService = categoryService;
        _productService = productService;
    }

    public static string GetTemplateCsv(CatalogImportKind kind) => kind switch
    {
        CatalogImportKind.Ingredients =>
            "\uFEFFnombre;unidad;stock_minimo\r\nHarina 000;kg;10\r\nLeche entera;lt;12\r\nHuevos;unidad;30\r\n",
        CatalogImportKind.Suppliers =>
            "\uFEFFnombre;cuit;condicion_iva\r\nMolinos del Sur;30712345671;Responsable Inscripto\r\nDistribuidora Centro;20123456789;Monotributista\r\n",
        CatalogImportKind.Products =>
            "\uFEFFnombre;precio;costo;categoria;activo\r\nMedialuna de manteca;1200;420;Panadería;si\r\nCafé doble;2800;650;Cafetería;si\r\n",
        _ => throw new InvalidOperationException("Tipo de importación inválido.")
    };

    public CatalogImportPreviewResult Preview(
        CatalogImportKind kind,
        string csvContent,
        DuplicateImportPolicy duplicatePolicy = DuplicateImportPolicy.Skip)
    {
        _storageAccessor.RequireModuleAccess(AppModule.RecipesAndCosts);
        var plan = BuildPlan(kind, csvContent, duplicatePolicy);
        var previews = plan.Entries.Select(e => e.Preview).ToList();

        return new CatalogImportPreviewResult(
            kind,
            plan.Delimiter,
            previews,
            previews.Count(r => r.Action == CatalogImportRowAction.Create),
            previews.Count(r => r.Action == CatalogImportRowAction.Update),
            previews.Count(r => r.Action == CatalogImportRowAction.Skip),
            previews.Count(r => r.Action == CatalogImportRowAction.Error));
    }

    public CatalogImportExecutionResult Execute(
        CatalogImportKind kind,
        string csvContent,
        DuplicateImportPolicy duplicatePolicy = DuplicateImportPolicy.Skip,
        User? actor = null)
    {
        _storageAccessor.RequireModuleAccess(AppModule.RecipesAndCosts);

        if (actor != null)
        {
            var requiredPermission = kind switch
            {
                CatalogImportKind.Ingredients => Permission.ManageStock,
                CatalogImportKind.Suppliers => Permission.ManagePurchasing,
                CatalogImportKind.Products => Permission.ManageCatalog,
                _ => throw new InvalidOperationException("Tipo de importación inválido.")
            };

            _storageAccessor.GetCurrent().RequireLivePermission(actor, requiredPermission);
        }

        var plan = BuildPlan(kind, csvContent, duplicatePolicy);
        var created = 0;
        var updated = 0;
        var skipped = 0;
        var categoriesCreated = 0;
        var rowErrors = new List<CatalogImportRowPreview>();

        var categoriesByName = kind == CatalogImportKind.Products
            ? _categoryService.GetAll().ToDictionary(c => c.Name.Trim(), c => c, StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (var entry in plan.Entries)
        {
            switch (entry.Preview.Action)
            {
                case CatalogImportRowAction.Skip:
                    skipped++;
                    break;
                case CatalogImportRowAction.Error:
                    rowErrors.Add(entry.Preview);
                    break;
                case CatalogImportRowAction.Create:
                case CatalogImportRowAction.Update:
                    try
                    {
                        entry.Apply(categoriesByName, out var didCreateCategory);
                        if (didCreateCategory) categoriesCreated++;
                        if (entry.Preview.Action == CatalogImportRowAction.Create) created++;
                        else updated++;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                    {
                        rowErrors.Add(entry.Preview with
                        {
                            Action = CatalogImportRowAction.Error,
                            Message = ex.Message
                        });
                    }
                    break;
            }
        }

        return new CatalogImportExecutionResult(
            created,
            updated,
            skipped,
            rowErrors.Count,
            categoriesCreated,
            rowErrors);
    }

    private sealed record PlannedEntry(
        CatalogImportRowPreview Preview,
        Func<Dictionary<string, ProductCategory>?, bool> ApplyAction)
    {
        public bool Apply(Dictionary<string, ProductCategory>? categoriesByName, out bool createdCategory)
        {
            createdCategory = ApplyAction(categoriesByName);
            return createdCategory;
        }
    }

    private sealed record ImportPlan(char Delimiter, List<PlannedEntry> Entries);

    private ImportPlan BuildPlan(CatalogImportKind kind, string csvContent, DuplicateImportPolicy duplicatePolicy)
    {
        var table = CsvParser.Parse(csvContent);
        return kind switch
        {
            CatalogImportKind.Ingredients => PlanIngredients(table, duplicatePolicy),
            CatalogImportKind.Suppliers => PlanSuppliers(table, duplicatePolicy),
            CatalogImportKind.Products => PlanProducts(table, duplicatePolicy),
            _ => throw new InvalidOperationException("Tipo de importación inválido.")
        };
    }

    private ImportPlan PlanIngredients(CsvTable table, DuplicateImportPolicy duplicatePolicy)
    {
        var existingByName = _ingredientService.GetAll()
            .GroupBy(i => i.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<PlannedEntry>(table.Rows.Count);

        foreach (var row in table.Rows)
        {
            var name = row.Get("nombre", "name", "ingrediente").Trim();
            var unitRaw = row.Get("unidad", "unit", "medida");
            var minStockRaw = row.Get("stock_minimo", "min_stock", "minimo");

            if (string.IsNullOrWhiteSpace(name))
            {
                entries.Add(ErrorEntry(row.LineNumber, "—", "Ingrediente", "Falta el nombre del ingrediente."));
                continue;
            }

            if (!TryNormalizeUnit(unitRaw, out var unit))
            {
                entries.Add(ErrorEntry(row.LineNumber, name, unitRaw, "Unidad inválida. Usá kg, gr, lt, ml o unidad."));
                continue;
            }

            var minStock = 0m;
            if (!string.IsNullOrWhiteSpace(minStockRaw))
            {
                if (!TryParseDecimal(minStockRaw, table.Delimiter, out minStock) || minStock < 0m)
                {
                    entries.Add(ErrorEntry(row.LineNumber, name, minStockRaw, "El stock mínimo debe ser un número mayor o igual a 0."));
                    continue;
                }
            }

            if (!seen.Add(name))
            {
                entries.Add(ErrorEntry(row.LineNumber, name, $"{unit}", "Ingrediente duplicado dentro del archivo CSV."));
                continue;
            }

            if (existingByName.TryGetValue(name, out var existing))
            {
                if (duplicatePolicy == DuplicateImportPolicy.Skip)
                {
                    entries.Add(SkipEntry(row.LineNumber, name, $"Ya existe ({existing.Unit})", "Omitido por duplicado."));
                    continue;
                }

                if (!string.Equals(existing.Unit, unit, StringComparison.Ordinal) &&
                    (existing.CurrentStock != 0m || _ingredientService.HasMovements(existing.Id)))
                {
                    entries.Add(ErrorEntry(
                        row.LineNumber,
                        name,
                        $"{existing.Unit} -> {unit}",
                        "No se puede cambiar la unidad de un ingrediente con stock o movimientos."));
                    continue;
                }

                var capturedExisting = existing;
                var capturedUnit = unit;
                var capturedMin = minStock;
                entries.Add(new PlannedEntry(
                    new CatalogImportRowPreview(row.LineNumber, name, $"{capturedUnit} · mín. {capturedMin:0.###}", CatalogImportRowAction.Update, "Actualizará unidad y mínimo."),
                    _ =>
                    {
                        _ingredientService.Update(new Ingredient
                        {
                            Id = capturedExisting.Id,
                            Name = name,
                            Unit = capturedUnit,
                            MinStock = capturedMin,
                            IsActive = capturedExisting.IsActive
                        });
                        return false;
                    }));
            }
            else
            {
                var capturedUnit = unit;
                var capturedMin = minStock;
                entries.Add(new PlannedEntry(
                    new CatalogImportRowPreview(row.LineNumber, name, $"{capturedUnit} · mín. {capturedMin:0.###}", CatalogImportRowAction.Create, "Se creará sin stock inicial."),
                    _ =>
                    {
                        _ingredientService.Add(new Ingredient
                        {
                            Name = name,
                            Unit = capturedUnit,
                            MinStock = capturedMin,
                            CurrentStock = 0m,
                            IsActive = true
                        });
                        return false;
                    }));
            }
        }

        return new ImportPlan(table.Delimiter, entries);
    }

    private ImportPlan PlanSuppliers(CsvTable table, DuplicateImportPolicy duplicatePolicy)
    {
        var existingByCuit = _supplierService.GetAll()
            .GroupBy(s => s.Cuit.Trim(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<PlannedEntry>(table.Rows.Count);

        foreach (var row in table.Rows)
        {
            var name = row.Get("nombre", "razon_social", "name", "proveedor").Trim();
            var cuitRaw = row.Get("cuit");
            var ivaRaw = row.Get("condicion_iva", "iva", "condicion_frente_al_iva", "tax_condition");

            if (string.IsNullOrWhiteSpace(name))
            {
                entries.Add(ErrorEntry(row.LineNumber, cuitRaw, "Proveedor", "Falta el nombre del proveedor."));
                continue;
            }

            if (!FiscalRules.TryNormalizeCuit(cuitRaw, out var cuit))
            {
                entries.Add(ErrorEntry(row.LineNumber, name, cuitRaw, "El CUIT no es válido."));
                continue;
            }

            if (!TryParseTaxCondition(ivaRaw, out var taxCondition))
            {
                entries.Add(ErrorEntry(row.LineNumber, name, ivaRaw, "Condición frente al IVA inválida (Responsable Inscripto, Monotributista o Exento)."));
                continue;
            }

            if (!seen.Add(cuit))
            {
                entries.Add(ErrorEntry(row.LineNumber, name, cuit, "CUIT duplicado dentro del archivo CSV."));
                continue;
            }

            if (existingByCuit.TryGetValue(cuit, out var existing))
            {
                if (duplicatePolicy == DuplicateImportPolicy.Skip)
                {
                    entries.Add(SkipEntry(row.LineNumber, name, $"CUIT {cuit}", "Omitido por CUIT existente."));
                    continue;
                }

                var capturedExisting = existing;
                var capturedCondition = taxCondition;
                entries.Add(new PlannedEntry(
                    new CatalogImportRowPreview(row.LineNumber, name, $"CUIT {cuit} · {FiscalRules.Label(capturedCondition)}", CatalogImportRowAction.Update, "Actualizará nombre y condición IVA."),
                    _ =>
                    {
                        _supplierService.Update(new Supplier
                        {
                            Id = capturedExisting.Id,
                            Name = name,
                            Cuit = cuit,
                            TaxCondition = capturedCondition
                        });
                        return false;
                    }));
            }
            else
            {
                var capturedCondition = taxCondition;
                entries.Add(new PlannedEntry(
                    new CatalogImportRowPreview(row.LineNumber, name, $"CUIT {cuit} · {FiscalRules.Label(capturedCondition)}", CatalogImportRowAction.Create, "Se creará el proveedor."),
                    _ =>
                    {
                        _supplierService.Add(new Supplier
                        {
                            Name = name,
                            Cuit = cuit,
                            TaxCondition = capturedCondition
                        });
                        return false;
                    }));
            }
        }

        return new ImportPlan(table.Delimiter, entries);
    }

    private ImportPlan PlanProducts(CsvTable table, DuplicateImportPolicy duplicatePolicy)
    {
        var existingByName = _productService.GetAll()
            .GroupBy(p => p.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var existingCategories = _categoryService.GetAll()
            .ToDictionary(c => c.Name.Trim(), c => c, StringComparer.OrdinalIgnoreCase);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<PlannedEntry>(table.Rows.Count);

        foreach (var row in table.Rows)
        {
            var name = row.Get("nombre", "name", "producto").Trim();
            var priceRaw = row.Get("precio", "price", "precio_venta");
            var costRaw = row.Get("costo", "cost");
            var categoryRaw = row.Get("categoria", "category").Trim();
            var activeRaw = row.Get("activo", "active", "habilitado");

            if (string.IsNullOrWhiteSpace(name))
            {
                entries.Add(ErrorEntry(row.LineNumber, "—", "Producto", "Falta el nombre del producto."));
                continue;
            }

            if (!TryParseDecimal(priceRaw, table.Delimiter, out var price) || price <= 0m)
            {
                entries.Add(ErrorEntry(row.LineNumber, name, priceRaw, "El precio debe ser mayor a 0."));
                continue;
            }

            decimal? cost = null;
            if (!string.IsNullOrWhiteSpace(costRaw))
            {
                if (!TryParseDecimal(costRaw, table.Delimiter, out var parsedCost) || parsedCost < 0m)
                {
                    entries.Add(ErrorEntry(row.LineNumber, name, costRaw, "El costo debe ser un número mayor o igual a 0."));
                    continue;
                }
                cost = parsedCost;
            }

            if (!TryParseBoolean(activeRaw, out var isActive))
            {
                entries.Add(ErrorEntry(row.LineNumber, name, activeRaw, "Valor inválido en 'activo' (usá si/no, true/false o 1/0)."));
                continue;
            }

            if (!seen.Add(name))
            {
                entries.Add(ErrorEntry(row.LineNumber, name, $"$ {price:0.##}", "Producto duplicado dentro del archivo CSV."));
                continue;
            }

            var categoryLabel = string.IsNullOrWhiteSpace(categoryRaw)
                ? "Sin categoría"
                : existingCategories.ContainsKey(categoryRaw)
                    ? categoryRaw
                    : $"{categoryRaw} (nueva)";

            if (existingByName.TryGetValue(name, out var existing))
            {
                if (duplicatePolicy == DuplicateImportPolicy.Skip)
                {
                    entries.Add(SkipEntry(row.LineNumber, name, $"$ {price:0.##} · {categoryLabel}", "Omitido por producto existente."));
                    continue;
                }

                var capturedExisting = existing;
                entries.Add(new PlannedEntry(
                    new CatalogImportRowPreview(row.LineNumber, name, $"$ {price:0.##} · {categoryLabel}", CatalogImportRowAction.Update, "Actualizará precio, costo y categoría."),
                    categories =>
                    {
                        var (catId, createdCategory) = ResolveOrCreateCategory(categoryRaw, categories);
                        _productService.Update(new Product
                        {
                            Id = capturedExisting.Id,
                            Name = name,
                            Price = price,
                            Cost = cost ?? capturedExisting.Cost,
                            CategoryId = string.IsNullOrWhiteSpace(categoryRaw) ? capturedExisting.CategoryId : catId,
                            RecipeId = capturedExisting.RecipeId,
                            IsActive = isActive,
                            // The CSV has no rate or option columns: Update replaces what it receives,
                            // so pass the rate the shop chose and the current option groups.
                            VatRate = capturedExisting.VatRate,
                            Description = capturedExisting.Description,
                            HiddenFromMenu = capturedExisting.HiddenFromMenu,
                            OptionGroups = ProductOptionRules.CloneGroups(capturedExisting.OptionGroups)
                        });
                        return createdCategory;
                    }));
            }
            else
            {
                entries.Add(new PlannedEntry(
                    new CatalogImportRowPreview(row.LineNumber, name, $"$ {price:0.##} · {categoryLabel}", CatalogImportRowAction.Create, "Se creará el producto."),
                    categories =>
                    {
                        var (catId, createdCategory) = ResolveOrCreateCategory(categoryRaw, categories);
                        _productService.Add(new Product
                        {
                            Name = name,
                            Price = price,
                            Cost = cost,
                            CategoryId = catId,
                            IsActive = isActive
                        });
                        return createdCategory;
                    }));
            }
        }

        return new ImportPlan(table.Delimiter, entries);
    }

    private (int? CategoryId, bool Created) ResolveOrCreateCategory(
        string categoryName,
        Dictionary<string, ProductCategory>? categoriesByName)
    {
        if (string.IsNullOrWhiteSpace(categoryName) || categoriesByName == null)
        {
            return (null, false);
        }

        if (categoriesByName.TryGetValue(categoryName, out var existing))
        {
            return (existing.Id, false);
        }

        var created = new ProductCategory { Name = categoryName };
        _categoryService.Add(created);
        categoriesByName[created.Name] = created;
        return (created.Id, true);
    }

    private static PlannedEntry SkipEntry(int line, string key, string summary, string message)
        => new(new CatalogImportRowPreview(line, key, summary, CatalogImportRowAction.Skip, message), _ => false);

    private static PlannedEntry ErrorEntry(int line, string key, string summary, string message)
        => new(new CatalogImportRowPreview(line, key, summary, CatalogImportRowAction.Error, message), _ => false);

    internal static bool TryNormalizeUnit(string? raw, out string unit)
    {
        unit = string.Empty;
        var norm = CsvParser.NormalizeHeader(raw);
        unit = norm switch
        {
            "kg" or "kilo" or "kilos" or "kilogramo" or "kilogramos" => "kg",
            "gr" or "g" or "grs" or "gramo" or "gramos" => "gr",
            "lt" or "l" or "litro" or "litros" => "lt",
            "ml" or "cc" or "mililitro" or "mililitros" => "ml",
            "unidad" or "u" or "un" or "ud" or "uni" or "unidades" => "unidad",
            _ => string.Empty
        };

        return !string.IsNullOrEmpty(unit);
    }

    internal static bool TryParseTaxCondition(string? raw, out TaxCondition condition)
    {
        var norm = CsvParser.NormalizeHeader(raw);
        switch (norm)
        {
            case "responsable_inscripto":
            case "ri":
            case "inscripto":
                condition = TaxCondition.ResponsableInscripto;
                return true;
            case "monotributista":
            case "monotributo":
            case "mono":
                condition = TaxCondition.Monotributista;
                return true;
            case "exento":
            case "exenta":
            case "ex":
                condition = TaxCondition.Exento;
                return true;
            default:
                condition = default;
                return false;
        }
    }

    internal static bool TryParseBoolean(string? raw, out bool value)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = true;
            return true;
        }

        var norm = CsvParser.NormalizeHeader(raw);
        switch (norm)
        {
            case "1":
            case "si":
            case "s":
            case "true":
            case "activo":
            case "activa":
            case "y":
            case "yes":
                value = true;
                return true;
            case "0":
            case "no":
            case "n":
            case "false":
            case "inactivo":
            case "inactiva":
                value = false;
                return true;
            default:
                value = false;
                return false;
        }
    }

    internal static bool TryParseDecimal(string? raw, char delimiter, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var cleaned = raw.Trim().Replace("$", string.Empty).Replace(" ", string.Empty);
        var lastComma = cleaned.LastIndexOf(',');
        var lastDot = cleaned.LastIndexOf('.');

        if (lastComma >= 0 && lastDot >= 0)
        {
            cleaned = lastComma > lastDot
                ? cleaned.Replace(".", string.Empty).Replace(',', '.')
                : cleaned.Replace(",", string.Empty);
        }
        else if (lastComma >= 0)
        {
            cleaned = cleaned.Replace(',', '.');
        }
        else if (delimiter == ';' && lastDot >= 0 && cleaned.Count(c => c == '.') > 1)
        {
            cleaned = cleaned.Replace(".", string.Empty);
        }

        return decimal.TryParse(
            cleaned,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out value);
    }
}
