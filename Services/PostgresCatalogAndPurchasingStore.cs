using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Transactional PostgreSQL store for catalog, recipes, stock ledger, and reconcilable purchase invoices.</summary>
public class PostgresCatalogAndPurchasingStore
{
    private readonly IDbContextFactory<GastroDbContext> _dbFactory;

    public PostgresCatalogAndPurchasingStore(IDbContextFactory<GastroDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<ProductCategory> CreateCategoryAsync(
        int businessId,
        string name,
        CancellationToken cancellationToken = default)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException("Ingresá un nombre para la categoría.");
        }

        var normalized = trimmed.ToLowerInvariant();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var duplicate = await db.ProductCategories
            .AsNoTracking()
            .AnyAsync(c => c.BusinessId == businessId && c.NormalizedName == normalized, cancellationToken);
        if (duplicate)
        {
            throw new InvalidOperationException("Ya existe una categoría con ese nombre.");
        }

        var category = new ProductCategory
        {
            BusinessId = businessId,
            Name = trimmed,
            NormalizedName = normalized
        };
        db.ProductCategories.Add(category);
        await db.SaveChangesAsync(cancellationToken);
        return category;
    }

    public async Task<Ingredient> CreateIngredientAsync(
        int businessId,
        int branchId,
        string name,
        string unit,
        decimal minStock = 0m,
        CancellationToken cancellationToken = default)
    {
        var trimmedName = (name ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
        {
            throw new InvalidOperationException("Ingresá un nombre para el ingrediente.");
        }

        var trimmedUnit = (unit ?? string.Empty).Trim();
        if (trimmedUnit.Length == 0)
        {
            throw new InvalidOperationException("Elegí una unidad válida.");
        }

        var ingredient = new Ingredient
        {
            BusinessId = businessId,
            BranchId = branchId,
            Name = trimmedName,
            Unit = trimmedUnit,
            CurrentStock = 0m,
            MinStock = minStock,
            IsActive = true
        };

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        db.Ingredients.Add(ingredient);
        await db.SaveChangesAsync(cancellationToken);
        return ingredient;
    }

    public async Task<Supplier> CreateSupplierAsync(
        int businessId,
        string name,
        string cuit,
        TaxCondition taxCondition,
        CancellationToken cancellationToken = default)
    {
        var trimmedName = (name ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
        {
            throw new InvalidOperationException("Ingresá un nombre para el proveedor.");
        }

        if (string.IsNullOrWhiteSpace(cuit))
        {
            throw new InvalidOperationException("Ingresá el CUIT del proveedor.");
        }

        if (!FiscalRules.TryNormalizeCuit(cuit, out var normalizedCuit))
        {
            throw new InvalidOperationException("El CUIT no es válido.");
        }

        if (!Enum.IsDefined(taxCondition))
        {
            throw new InvalidOperationException("Elegí la condición frente al IVA del proveedor.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var duplicate = await db.Suppliers
            .AsNoTracking()
            .AnyAsync(s => s.BusinessId == businessId && s.Cuit == normalizedCuit, cancellationToken);
        if (duplicate)
        {
            throw new InvalidOperationException("Ya existe un proveedor con ese CUIT.");
        }

        var supplier = new Supplier
        {
            BusinessId = businessId,
            Name = trimmedName,
            Cuit = normalizedCuit,
            TaxCondition = taxCondition
        };
        db.Suppliers.Add(supplier);
        await db.SaveChangesAsync(cancellationToken);
        return supplier;
    }

    public async Task<Recipe> CreateRecipeAsync(
        int businessId,
        string name,
        int yield,
        IReadOnlyList<RecipeIngredient> ingredients,
        decimal wastePercent = 0m,
        IReadOnlyList<RecipeSubRecipe>? subRecipes = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedName = (name ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
        {
            throw new InvalidOperationException("Ingresá un nombre para la receta.");
        }

        RecipeCostMath.ValidateWastePercent(wastePercent, "La merma de la receta");
        foreach (var ing in ingredients)
        {
            RecipeCostMath.ValidateWastePercent(ing.WastePercent, "La merma del ingrediente");
        }

        var subList = subRecipes ?? Array.Empty<RecipeSubRecipe>();
        var seenSubIds = new HashSet<int>();
        foreach (var sr in subList)
        {
            if (sr.Quantity <= 0m)
                throw new InvalidOperationException("La cantidad de porciones de cada subreceta debe ser mayor a cero.");
            RecipeCostMath.ValidateWastePercent(sr.WastePercent, "La merma de la subreceta");
            if (!seenSubIds.Add(sr.SubRecipeId))
                throw new InvalidOperationException("No se puede repetir la misma subreceta.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var targetSubs = new Dictionary<int, string>();
        if (subList.Count > 0)
        {
            var ids = subList.Select(s => s.SubRecipeId).ToList();
            targetSubs = await db.Recipes
                .AsNoTracking()
                .Where(r => r.BusinessId == businessId && ids.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.Name, cancellationToken);
            if (targetSubs.Count != ids.Count)
                throw new InvalidOperationException("La subreceta seleccionada no existe.");
        }

        var recipe = new Recipe
        {
            BusinessId = businessId,
            Name = trimmedName,
            Yield = Math.Max(yield, 1),
            WastePercent = wastePercent,
            CreatedAt = DateTime.UtcNow,
            Ingredients = ingredients.Select(i => new RecipeIngredient
            {
                IngredientId = i.IngredientId,
                IngredientName = i.IngredientName,
                Quantity = i.Quantity,
                Unit = i.Unit,
                WastePercent = i.WastePercent
            }).ToList(),
            SubRecipes = subList.Select(s => new RecipeSubRecipe
            {
                SubRecipeId = s.SubRecipeId,
                SubRecipeName = targetSubs[s.SubRecipeId],
                Quantity = s.Quantity,
                WastePercent = s.WastePercent
            }).ToList()
        };

        db.Recipes.Add(recipe);
        await db.SaveChangesAsync(cancellationToken);
        await RecalculateBusinessRecipeCostsAsync(db, businessId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return recipe;
    }

    public async Task DeleteRecipeAsync(
        int businessId,
        int recipeId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var linked = await db.Products
            .AsNoTracking()
            .AnyAsync(p => p.BusinessId == businessId && p.RecipeId == recipeId, cancellationToken);
        if (linked)
        {
            throw new InvalidOperationException("No se puede eliminar la receta porque está vinculada a uno o más productos.");
        }

        var usedAsSubRecipe = await db.RecipeSubRecipes
            .AsNoTracking()
            .AnyAsync(sr => sr.SubRecipeId == recipeId && db.Recipes.Any(r => r.Id == sr.RecipeId && r.BusinessId == businessId), cancellationToken);
        if (usedAsSubRecipe)
        {
            throw new InvalidOperationException("No se puede eliminar la receta porque es usada como subreceta en otra receta.");
        }

        var recipe = await db.Recipes
            .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.Id == recipeId, cancellationToken);
        if (recipe == null)
        {
            return;
        }

        db.Recipes.Remove(recipe);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<Product> CreateProductAsync(
        int businessId,
        string name,
        decimal price,
        decimal? cost = null,
        int? categoryId = null,
        int? recipeId = null,
        bool isActive = true,
        CancellationToken cancellationToken = default)
    {
        var trimmedName = (name ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
        {
            throw new InvalidOperationException("Ingresá un nombre para el producto.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        if (categoryId.HasValue)
        {
            var catExists = await db.ProductCategories
                .AsNoTracking()
                .AnyAsync(c => c.BusinessId == businessId && c.Id == categoryId.Value, cancellationToken);
            if (!catExists)
            {
                throw new ArgumentException("La categoría seleccionada no existe.", nameof(categoryId));
            }
        }

        if (recipeId.HasValue)
        {
            var recipeExists = await db.Recipes
                .AsNoTracking()
                .AnyAsync(r => r.BusinessId == businessId && r.Id == recipeId.Value, cancellationToken);
            if (!recipeExists)
            {
                throw new ArgumentException("La receta seleccionada no existe.", nameof(recipeId));
            }
        }

        var product = new Product
        {
            BusinessId = businessId,
            Name = trimmedName,
            Price = price,
            Cost = cost,
            CategoryId = categoryId,
            RecipeId = recipeId,
            IsActive = isActive
        };

        db.Products.Add(product);
        await db.SaveChangesAsync(cancellationToken);
        return product;
    }

    public async Task<Invoice> RegisterInvoiceAsync(
        int businessId,
        int branchId,
        Invoice invoice,
        User? actor,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        await EnsureCanManagePurchasingAsync(db, businessId, actor, cancellationToken);
        var prepared = await PrepareAndInsertInvoiceAsync(db, businessId, branchId, invoice, replacesInvoiceId: null, actor, cancellationToken);
        await RecalculateBusinessRecipeCostsAsync(db, businessId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return prepared;
    }

    public async Task<Invoice> CancelInvoiceAsync(
        int businessId,
        int branchId,
        int invoiceId,
        string reason,
        User? actor,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
        {
            throw new InvalidOperationException("Debe indicar el motivo de la anulación de la factura.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureCanManagePurchasingAsync(db, businessId, actor, cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var invoice = await db.Invoices
            .Include(i => i.Items)
            .FirstOrDefaultAsync(i => i.BusinessId == businessId && i.BranchId == branchId && i.Id == invoiceId, cancellationToken)
            ?? throw new InvalidOperationException("La factura no existe.");

        if (invoice.Status == InvoiceStatus.Cancelled)
        {
            throw new InvalidOperationException("La factura ya está anulada.");
        }

        var now = DateTime.UtcNow;
        await ApplyInvoiceReversalMovementsAsync(db, businessId, branchId, invoice, trimmedReason, actor, now, cancellationToken);

        invoice.Status = InvoiceStatus.Cancelled;
        invoice.CancelledAt = now;
        invoice.CancelledByUserId = actor?.Id;
        invoice.CancelledByUsername = actor?.Username;
        invoice.CancellationReason = trimmedReason;

        await db.SaveChangesAsync(cancellationToken);
        await RecalculateBusinessRecipeCostsAsync(db, businessId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return invoice;
    }

    public async Task<Invoice> CorrectInvoiceAsync(
        int businessId,
        int branchId,
        int originalInvoiceId,
        Invoice replacement,
        string reason,
        User? actor,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
        {
            throw new InvalidOperationException("Debe indicar el motivo de la corrección de la factura.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureCanManagePurchasingAsync(db, businessId, actor, cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var original = await db.Invoices
            .Include(i => i.Items)
            .FirstOrDefaultAsync(i => i.BusinessId == businessId && i.BranchId == branchId && i.Id == originalInvoiceId, cancellationToken)
            ?? throw new InvalidOperationException("La factura no existe.");

        if (original.Status == InvoiceStatus.Cancelled)
        {
            throw new InvalidOperationException("No se puede corregir una factura que ya está anulada.");
        }

        var now = DateTime.UtcNow;
        await ApplyInvoiceReversalMovementsAsync(db, businessId, branchId, original, trimmedReason, actor, now, cancellationToken);

        original.Status = InvoiceStatus.Cancelled;
        original.CancelledAt = now;
        original.CancelledByUserId = actor?.Id;
        original.CancelledByUsername = actor?.Username;
        original.CancellationReason = trimmedReason;

        var storedReplacement = await PrepareAndInsertInvoiceAsync(
            db, businessId, branchId, replacement, replacesInvoiceId: original.Id, actor, cancellationToken);

        await RecalculateBusinessRecipeCostsAsync(db, businessId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return storedReplacement;
    }

    private static async Task<Invoice> PrepareAndInsertInvoiceAsync(
        GastroDbContext db,
        int businessId,
        int branchId,
        Invoice input,
        int? replacesInvoiceId,
        User? actor,
        CancellationToken cancellationToken)
    {
        var business = await db.Businesses
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == businessId, cancellationToken)
            ?? throw new InvalidOperationException("El negocio no existe.");
        if (!business.TaxCondition.HasValue)
        {
            throw new InvalidOperationException("Configurá la condición frente al IVA del negocio en Datos fiscales antes de registrar facturas.");
        }

        var supplier = await db.Suppliers
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.BusinessId == businessId && s.Id == input.SupplierId, cancellationToken)
            ?? throw new InvalidOperationException("Seleccioná un proveedor.");
        if (!supplier.HasFiscalData)
        {
            throw new InvalidOperationException("Completá el CUIT y la condición frente al IVA del proveedor antes de registrar la factura.");
        }

        ValidateFiscalRules(input, supplier.TaxCondition!.Value, business.TaxCondition.Value);

        var stored = new Invoice
        {
            BusinessId = businessId,
            BranchId = branchId,
            Date = input.Date == default ? DateTime.UtcNow : input.Date,
            SupplierId = supplier.Id,
            InvoiceNumber = input.InvoiceNumber ?? string.Empty,
            Notes = input.Notes ?? string.Empty,
            Type = input.Type,
            Legend = input.Legend,
            ContainedVat = input.ContainedVat,
            Status = InvoiceStatus.Active,
            ReplacesInvoiceId = replacesInvoiceId,
            Items = input.Items.Select(i => new InvoiceItem
            {
                IngredientId = i.IngredientId,
                IngredientName = i.IngredientName,
                Quantity = i.Quantity,
                Unit = i.Unit,
                UnitPrice = i.UnitPrice,
                VatRate = i.VatRate
            }).ToList(),
            OtherTaxes = input.OtherTaxes.Select(t => new InvoiceTax
            {
                Kind = t.Kind,
                Detail = (t.Detail ?? string.Empty).Trim(),
                Amount = t.Amount
            }).ToList()
        };

        db.Invoices.Add(stored);
        await db.SaveChangesAsync(cancellationToken);

        var now = DateTime.UtcNow;
        var ingredientIds = stored.Items.Select(i => i.IngredientId).Distinct().ToList();
        var ingredients = await db.Ingredients
            .Where(i => i.BusinessId == businessId && i.BranchId == branchId && ingredientIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, cancellationToken);

        foreach (var item in stored.Items)
        {
            if (!ingredients.TryGetValue(item.IngredientId, out var ingredient)) continue;
            var converted = UnitConverter.Convert(item.Quantity, item.Unit, ingredient.Unit);
            if (!converted.HasValue) continue;
            if (converted.Value <= 0m)
            {
                throw new InvalidOperationException("La cantidad de cada ítem de la factura debe ser positiva.");
            }

            var previous = ingredient.CurrentStock;
            var resulting = checked(previous + converted.Value);
            ingredient.CurrentStock = resulting;

            db.StockMovements.Add(new StockMovement
            {
                BusinessId = businessId,
                BranchId = branchId,
                IngredientId = ingredient.Id,
                Date = now,
                Type = StockMovementType.InvoiceReceipt,
                Quantity = converted.Value,
                Unit = ingredient.Unit,
                PreviousStock = previous,
                ResultingStock = resulting,
                UserId = actor?.Id,
                Username = actor?.Username,
                InvoiceId = stored.Id
            });
        }

        return stored;
    }

    private static async Task ApplyInvoiceReversalMovementsAsync(
        GastroDbContext db,
        int businessId,
        int branchId,
        Invoice invoice,
        string reason,
        User? actor,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var ingredientIds = invoice.Items.Select(i => i.IngredientId).Distinct().ToList();
        var ingredients = await db.Ingredients
            .Where(i => i.BusinessId == businessId && i.BranchId == branchId && ingredientIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, cancellationToken);

        foreach (var item in invoice.Items)
        {
            if (!ingredients.TryGetValue(item.IngredientId, out var ingredient)) continue;
            var converted = UnitConverter.Convert(item.Quantity, item.Unit, ingredient.Unit);
            if (!converted.HasValue || converted.Value <= 0m) continue;

            var delta = -converted.Value;
            var previous = ingredient.CurrentStock;
            var resulting = checked(previous + delta);
            ingredient.CurrentStock = resulting;

            db.StockMovements.Add(new StockMovement
            {
                BusinessId = businessId,
                BranchId = branchId,
                IngredientId = ingredient.Id,
                Date = now,
                Type = StockMovementType.InvoiceReversal,
                Quantity = delta,
                Unit = ingredient.Unit,
                PreviousStock = previous,
                ResultingStock = resulting,
                Reason = reason,
                UserId = actor?.Id,
                Username = actor?.Username,
                InvoiceId = invoice.Id
            });
        }
    }

    private static async Task RecalculateBusinessRecipeCostsAsync(
        GastroDbContext db,
        int businessId,
        CancellationToken cancellationToken)
    {
        var businessCondition = await db.Businesses
            .AsNoTracking()
            .Where(b => b.Id == businessId)
            .Select(b => b.TaxCondition)
            .FirstOrDefaultAsync(cancellationToken);

        var activeInvoices = await db.Invoices
            .AsNoTracking()
            .Include(i => i.Items)
            .Where(i => i.BusinessId == businessId && i.Status == InvoiceStatus.Active)
            .OrderByDescending(i => i.Date)
            .ThenByDescending(i => i.Id)
            .ToListAsync(cancellationToken);

        var ingredients = await db.Ingredients
            .AsNoTracking()
            .Where(i => i.BusinessId == businessId)
            .ToDictionaryAsync(i => i.Id, cancellationToken);

        var recipes = await db.Recipes
            .Include(r => r.Ingredients)
            .Include(r => r.SubRecipes)
            .Where(r => r.BusinessId == businessId)
            .ToListAsync(cancellationToken);

        var byId = recipes.ToDictionary(r => r.Id);
        var ordered = new List<Recipe>(recipes.Count);
        var visitState = new Dictionary<int, int>();

        void VisitRecipe(Recipe r)
        {
            if (visitState.ContainsKey(r.Id)) return;
            visitState[r.Id] = 1;
            foreach (var sr in r.SubRecipes)
            {
                if (byId.TryGetValue(sr.SubRecipeId, out var child) && !visitState.ContainsKey(child.Id))
                    VisitRecipe(child);
            }
            visitState[r.Id] = 2;
            ordered.Add(r);
        }

        foreach (var r in recipes) VisitRecipe(r);

        var now = DateTime.UtcNow;
        foreach (var recipe in ordered)
        {
            decimal totalCost = 0m;
            bool hasUnknownCost = false;

            foreach (var ri in recipe.Ingredients)
            {
                var latest = activeInvoices
                    .SelectMany(inv => inv.Items.Select(item => (Invoice: inv, Item: item)))
                    .FirstOrDefault(entry => entry.Item.IngredientId == ri.IngredientId);

                if (latest.Item == null)
                {
                    ri.UnitPrice = 0m;
                    ri.Subtotal = 0m;
                    hasUnknownCost = true;
                    continue;
                }

                var unitCost = FiscalRules.UnitCost(latest.Invoice, latest.Item, businessCondition);
                if (unitCost <= 0m || !ingredients.TryGetValue(ri.IngredientId, out var ing) || !UnitConverter.AreCompatible(ri.Unit, ing.Unit))
                {
                    ri.UnitPrice = 0m;
                    ri.Subtotal = 0m;
                    hasUnknownCost = true;
                    continue;
                }

                var netWithWaste = ri.WastePercent is >= 0m and < 100m
                    ? RecipeCostMath.ApplyWaste(ri.Quantity, ri.WastePercent)
                    : ri.Quantity;
                var convertedQty = UnitConverter.Convert(netWithWaste, ri.Unit, ing.Unit);

                if (!convertedQty.HasValue)
                {
                    ri.UnitPrice = 0m;
                    ri.Subtotal = 0m;
                    hasUnknownCost = true;
                    continue;
                }

                ri.UnitPrice = unitCost;
                ri.Subtotal = convertedQty.Value * unitCost;
                totalCost += ri.Subtotal;
            }

            foreach (var sr in recipe.SubRecipes)
            {
                if (!byId.TryGetValue(sr.SubRecipeId, out var child))
                {
                    sr.UnitCost = 0m;
                    sr.Subtotal = 0m;
                    hasUnknownCost = true;
                    continue;
                }

                sr.SubRecipeName = child.Name;
                var grossPortions = sr.WastePercent is >= 0m and < 100m
                    ? RecipeCostMath.ApplyWaste(sr.Quantity, sr.WastePercent)
                    : sr.Quantity;
                sr.UnitCost = child.UnitCost;
                sr.Subtotal = grossPortions * child.UnitCost;
                if (child.HasUnknownCost || child.UnitCost <= 0m)
                    hasUnknownCost = true;
                totalCost += sr.Subtotal;
            }

            var prev = recipe.LastCalculatedCost;
            var effectiveYield = recipe.WastePercent is >= 0m and < 100m
                ? RecipeCostMath.EffectiveYield(recipe.Yield, recipe.WastePercent)
                : Math.Max(recipe.Yield, 1);
            recipe.TotalCost = totalCost;
            recipe.UnitCost = effectiveYield > 0m ? totalCost / effectiveYield : 0m;
            recipe.HasUnknownCost = hasUnknownCost;
            recipe.CostIndicator = prev > 0m
                ? (Math.Abs(recipe.UnitCost - prev) / prev) switch
                {
                    >= 0.30m => "red",
                    >= 0.10m => "yellow",
                    _ => "green"
                }
                : "green";
            recipe.LastCalculatedCost = recipe.UnitCost;
            recipe.LastCalculatedAt = now;
        }
    }

    private static void ValidateFiscalRules(Invoice invoice, TaxCondition supplierCondition, TaxCondition businessCondition)
    {
        var expected = FiscalRules.ExpectedInvoiceType(supplierCondition, businessCondition);
        if (invoice.Type != expected)
            throw new InvalidOperationException($"Un proveedor {FiscalRules.Label(supplierCondition)} debe emitirte factura {expected}.");

        if (!Enum.IsDefined(invoice.Legend))
            throw new InvalidOperationException("La leyenda de la factura no es válida.");
        if (invoice.Legend != InvoiceLegend.None && expected != InvoiceType.A)
            throw new InvalidOperationException("La leyenda solo corresponde a facturas A.");

        if (expected == InvoiceType.A)
        {
            if (invoice.Items.Any(i => !i.VatRate.HasValue || !FiscalRules.VatRates.Contains(i.VatRate.Value)))
                throw new InvalidOperationException("Elegí una alícuota de IVA válida para cada ítem de la factura A.");
        }
        else if (invoice.Items.Any(i => i.VatRate.HasValue))
        {
            throw new InvalidOperationException($"Las facturas {expected} no discriminan IVA por ítem.");
        }

        if (invoice.ContainedVat.HasValue)
        {
            if (expected != InvoiceType.B)
                throw new InvalidOperationException("El IVA contenido solo se informa en facturas B.");
            if (invoice.ContainedVat.Value < 0m || invoice.ContainedVat.Value >= invoice.Total)
                throw new InvalidOperationException("El IVA contenido debe ser mayor o igual a cero y menor que el total de la factura.");
        }

        if (invoice.OtherTaxes.Any(t => !Enum.IsDefined(t.Kind)))
            throw new InvalidOperationException("El tipo de tributo no es válido.");
        if (invoice.OtherTaxes.Any(t => t.Amount <= 0m))
            throw new InvalidOperationException("El importe de cada tributo debe ser mayor a cero.");
        if (expected != InvoiceType.A && invoice.OtherTaxes.Any(t => t.Kind == InvoiceTaxKind.PercepcionIva))
            throw new InvalidOperationException("La percepción de IVA solo corresponde a facturas A.");
        if (invoice.OtherTaxes.Any(t => t.Kind == InvoiceTaxKind.PercepcionIibb && string.IsNullOrWhiteSpace(t.Detail)))
            throw new InvalidOperationException("Indicá la jurisdicción de la percepción de IIBB.");
        if (invoice.OtherTaxes.Any(t => t.Kind == InvoiceTaxKind.OtrosTributos && string.IsNullOrWhiteSpace(t.Detail)))
            throw new InvalidOperationException("Describí el tributo.");
    }

    private static async Task EnsureCanManagePurchasingAsync(
        GastroDbContext db,
        int businessId,
        User? actor,
        CancellationToken cancellationToken)
    {
        if (actor == null)
        {
            return;
        }

        var live = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == actor.Id && u.BusinessId == businessId, cancellationToken);

        if (live == null || !live.IsActive || !actor.IsActive
            || string.IsNullOrWhiteSpace(live.Username)
            || live.Username != actor.Username
            || live.PasswordHash != actor.PasswordHash
            || live.Role != actor.Role
            || !RolePermissions.HasPermission(live.Role, Permission.ManagePurchasing))
        {
            throw new UnauthorizedAccessException("Se requiere un usuario administrador vigente.");
        }
    }
}
