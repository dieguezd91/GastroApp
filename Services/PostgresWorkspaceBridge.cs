using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Bridges DataStorageService workspace state to PostgreSQL when database persistence is enabled, retiring data.json writes.</summary>
public class PostgresWorkspaceBridge
{
    private const string WorkspaceInitScope = "workspace_init";

    private readonly IDbContextFactory<GastroDbContext> _dbFactory;
    private readonly object _syncLock = new();

    public PostgresWorkspaceBridge(IDbContextFactory<GastroDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task InitializeWorkspaceAsync(
        DataStorageService storage,
        int businessId,
        int branchId,
        string? legacyDataFilePath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var alreadyInitialized = await db.IdempotencyRecords
            .AsNoTracking()
            .AnyAsync(r => r.BusinessId == businessId && r.OperationScope == WorkspaceInitScope, cancellationToken);

        var hasData = await HasWorkspaceDomainDataAsync(db, businessId, cancellationToken);
        if (!alreadyInitialized && !hasData)
        {
            var initialSnapshot = BuildInitialSnapshot(db, businessId, legacyDataFilePath);
            PersistSnapshotLocked(db, initialSnapshot, businessId, branchId, markWorkspaceInitialized: true);
        }
        else if (!alreadyInitialized)
        {
            await EnsureWorkspaceInitMarkerAsync(db, businessId, branchId, cancellationToken);
        }

        await HydrateAsync(db, storage, businessId, branchId, cancellationToken);
        storage.AttachPostgresBridge(this, businessId, branchId);
    }

    public void LoadTenantWorkspace(DataStorageService storage, int businessId, int branchId)
    {
        ArgumentNullException.ThrowIfNull(storage);

        // Must stay strictly synchronous: called from Blazor Server's RendererSynchronizationContext where
        // sync-over-async (.GetAwaiter().GetResult()) deadlocks on the first EF Core await.
        using var db = _dbFactory.CreateDbContext();
        EnsureWorkspaceInitMarker(db, businessId, branchId);
        Hydrate(db, storage, businessId, branchId);
        storage.AttachPostgresBridge(this, businessId, branchId);
    }

    public int ResolveBranchId(int businessId, int? requestedBranchId)
    {
        using var db = _dbFactory.CreateDbContext();
        if (requestedBranchId is > 0)
        {
            var valid = db.Branches
                .AsNoTracking()
                .Any(b => b.Id == requestedBranchId.Value && b.BusinessId == businessId && b.IsActive);
            if (valid)
            {
                return requestedBranchId.Value;
            }
        }

        return db.Branches
            .AsNoTracking()
            .Where(b => b.BusinessId == businessId && b.IsActive)
            .OrderByDescending(b => b.IsMain)
            .ThenBy(b => b.Id)
            .Select(b => b.Id)
            .FirstOrDefault();
    }

    public List<User> ReadTenantUsers(int businessId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.Users
            .AsNoTracking()
            .Where(u => u.BusinessId == businessId)
            .OrderBy(u => u.Id)
            .ToList();
    }

    public int ReadGlobalMaxUserId()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.Users.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0;
    }

    public Dictionary<string, int> ReadGlobalMaxIds()
    {
        using var db = _dbFactory.CreateDbContext();
        return new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["Products"] = db.Products.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["ProductCategories"] = db.ProductCategories.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Sales"] = db.Sales.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["SaleRefunds"] = db.SaleRefunds.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["StockMovements"] = db.StockMovements.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["StockCounts"] = db.StockCounts.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["CashRegisters"] = db.CashRegisters.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["CashMovements"] = db.CashMovements.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Users"] = db.Users.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Ingredients"] = db.Ingredients.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Suppliers"] = db.Suppliers.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Invoices"] = db.Invoices.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Recipes"] = db.Recipes.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["FiscalDocuments"] = db.FiscalDocuments.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0
        };
    }

    public void SyncSnapshot(DataStorageService storage, int businessId, int branchId)
    {
        ArgumentNullException.ThrowIfNull(storage);

        // Lock hierarchy: always acquire storage.SyncRoot before _syncLock (matches StockCountService -> SaveToFile).
        lock (storage.SyncRoot)
        {
            lock (_syncLock)
            {
                using var db = _dbFactory.CreateDbContext();
                PersistSnapshotLocked(db, storage, businessId, branchId, markWorkspaceInitialized: true);
            }
        }
    }

    public void ReplaceTenantWorkspace(
        DataStorageService source,
        int businessId,
        int branchId,
        bool clearPosCartDrafts = true,
        bool allBranches = true)
    {
        ArgumentNullException.ThrowIfNull(source);

        lock (source.SyncRoot)
        {
            lock (_syncLock)
            {
                using var db = _dbFactory.CreateDbContext();
                PersistSnapshotLocked(
                    db,
                    source,
                    businessId,
                    branchId,
                    markWorkspaceInitialized: true,
                    clearPosCartDrafts: clearPosCartDrafts,
                    allBranches: allBranches);
            }
        }
    }

    public void ResetWorkspace(DataStorageService storage, int businessId, int branchId, User keptAdmin)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(keptAdmin);

        // Lock hierarchy: always acquire storage.SyncRoot before _syncLock.
        lock (storage.SyncRoot)
        {
            lock (_syncLock)
            {
                using var db = _dbFactory.CreateDbContext();
                using var tx = db.Database.BeginTransaction();

                DeleteTenantOperationalData(db, businessId, branchId, keepInitMarker: true, clearPosCartDrafts: true, allBranches: true);

                var removedSessionQuery = db.UserSessions
                    .Where(s => s.BusinessId == businessId && s.UserId != keptAdmin.Id);
                removedSessionQuery.ExecuteDelete();

                db.Users
                    .Where(u => u.BusinessId == businessId && u.Id != keptAdmin.Id)
                    .ExecuteDelete();

                var business = db.Businesses.FirstOrDefault(b => b.Id == businessId);
                if (business != null)
                {
                    business.TaxCondition = null;
                    business.OperationalSettingsJson = null;
                    db.SaveChanges();
                }

                tx.Commit();
            }
        }
    }

    private static DataStorageService BuildInitialSnapshot(
        GastroDbContext db,
        int businessId,
        string? legacyDataFilePath)
    {
        if (!string.IsNullOrWhiteSpace(legacyDataFilePath) && File.Exists(legacyDataFilePath))
        {
            return DataStorageService.LoadLegacyReadOnly(legacyDataFilePath);
        }

        var existingUsers = db.Users
            .AsNoTracking()
            .Where(u => u.BusinessId == businessId)
            .OrderBy(u => u.Id)
            .ToList();

        return DataStorageService.CreateSeedSnapshot(existingUsers);
    }

    private static async Task<bool> HasWorkspaceDomainDataAsync(
        GastroDbContext db,
        int businessId,
        CancellationToken cancellationToken)
    {
        return await db.Products.AsNoTracking().AnyAsync(p => p.BusinessId == businessId, cancellationToken)
            || await db.ProductCategories.AsNoTracking().AnyAsync(c => c.BusinessId == businessId, cancellationToken)
            || await db.Recipes.AsNoTracking().AnyAsync(r => r.BusinessId == businessId, cancellationToken)
            || await db.Ingredients.AsNoTracking().AnyAsync(i => i.BusinessId == businessId, cancellationToken)
            || await db.Suppliers.AsNoTracking().AnyAsync(s => s.BusinessId == businessId, cancellationToken)
            || await db.Invoices.AsNoTracking().AnyAsync(i => i.BusinessId == businessId, cancellationToken)
            || await db.CashRegisters.AsNoTracking().AnyAsync(r => r.BusinessId == businessId, cancellationToken)
            || await db.Sales.AsNoTracking().AnyAsync(s => s.BusinessId == businessId, cancellationToken)
            || await db.StockCounts.AsNoTracking().AnyAsync(c => c.BusinessId == businessId, cancellationToken)
            || await db.Users.AsNoTracking().CountAsync(u => u.BusinessId == businessId, cancellationToken) > 1;
    }

    private static void EnsureWorkspaceInitMarker(GastroDbContext db, int businessId, int branchId)
    {
        var exists = db.IdempotencyRecords
            .AsNoTracking()
            .Any(r => r.BusinessId == businessId && r.OperationScope == WorkspaceInitScope);
        if (exists)
        {
            return;
        }

        db.IdempotencyRecords.Add(new IdempotencyRecord
        {
            BusinessId = businessId,
            BranchId = branchId,
            OperationScope = WorkspaceInitScope,
            ClientOperationId = Guid.Empty,
            PayloadHash = "initialized",
            ResourceId = businessId,
            CreatedAtUtc = DateTime.UtcNow
        });
        db.SaveChanges();
    }

    private static async Task EnsureWorkspaceInitMarkerAsync(
        GastroDbContext db,
        int businessId,
        int branchId,
        CancellationToken cancellationToken)
    {
        var exists = await db.IdempotencyRecords
            .AsNoTracking()
            .AnyAsync(r => r.BusinessId == businessId && r.OperationScope == WorkspaceInitScope, cancellationToken)
            .ConfigureAwait(false);
        if (exists)
        {
            return;
        }

        db.IdempotencyRecords.Add(new IdempotencyRecord
        {
            BusinessId = businessId,
            BranchId = branchId,
            OperationScope = WorkspaceInitScope,
            ClientOperationId = Guid.Empty,
            PayloadHash = "initialized",
            ResourceId = businessId,
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void PersistSnapshotLocked(
        GastroDbContext db,
        DataStorageService source,
        int businessId,
        int branchId,
        bool markWorkspaceInitialized,
        bool clearPosCartDrafts = false,
        bool allBranches = false)
    {
        db.ChangeTracker.Clear();
        using var tx = db.Database.BeginTransaction();

        var business = db.Businesses.FirstOrDefault(b => b.Id == businessId)
            ?? throw new InvalidOperationException($"El negocio {businessId} no existe.");

        DeleteTenantOperationalData(db, businessId, branchId, keepInitMarker: true, clearPosCartDrafts: clearPosCartDrafts, allBranches: allBranches);
        SyncUsers(db, source.Users, businessId, branchId);

        business.TaxCondition = source.BusinessSettings?.TaxCondition;
        business.OperationalSettingsJson = BusinessSettingsService.SerializeOperationalSettings(source.BusinessSettings?.Operational);
        db.SaveChanges();

        var categories = source.ProductCategories
            .Where(c => c != null)
            .Select(c => new ProductCategory
            {
                Id = c.Id,
                BusinessId = businessId,
                Name = (c.Name ?? string.Empty).Trim(),
                NormalizedName = (c.Name ?? string.Empty).Trim().ToLowerInvariant()
            })
            .ToList();
        if (categories.Count > 0)
        {
            db.ProductCategories.AddRange(categories);
            db.SaveChanges();
        }

        var ingredients = source.Ingredients
            .Where(i => i != null)
            .Select(i => new Ingredient
            {
                Id = i.Id,
                BusinessId = businessId,
                BranchId = branchId,
                Name = i.Name ?? string.Empty,
                Unit = i.Unit ?? string.Empty,
                IsActive = i.IsActive,
                CurrentStock = i.CurrentStock,
                MinStock = i.MinStock
            })
            .ToList();
        if (ingredients.Count > 0)
        {
            db.Ingredients.AddRange(ingredients);
            db.SaveChanges();
        }

        SyncSuppliers(db, source.Suppliers, businessId);

        var recipes = source.Recipes
            .Where(r => r != null)
            .Select(r => new Recipe
            {
                Id = r.Id,
                BusinessId = businessId,
                Name = r.Name ?? string.Empty,
                Yield = Math.Max(r.Yield, 1),
                WastePercent = r.WastePercent,
                CreatedAt = r.CreatedAt,
                TotalCost = r.TotalCost,
                UnitCost = r.UnitCost,
                HasUnknownCost = r.HasUnknownCost,
                LastCalculatedCost = r.LastCalculatedCost,
                LastCalculatedAt = r.LastCalculatedAt,
                CostIndicator = string.IsNullOrWhiteSpace(r.CostIndicator) ? "green" : r.CostIndicator,
                Ingredients = (r.Ingredients ?? []).Select(ri => new RecipeIngredient
                {
                    RecipeId = r.Id,
                    IngredientId = ri.IngredientId,
                    IngredientName = ri.IngredientName ?? string.Empty,
                    Quantity = ri.Quantity,
                    Unit = ri.Unit ?? string.Empty,
                    WastePercent = ri.WastePercent,
                    UnitPrice = ri.UnitPrice,
                    Subtotal = ri.Subtotal
                }).ToList()
            })
            .ToList();
        if (recipes.Count > 0)
        {
            db.Recipes.AddRange(recipes);
            db.SaveChanges();

            var validRecipeIds = recipes.Select(r => r.Id).ToHashSet();
            var subRecipes = source.Recipes
                .Where(r => r != null)
                .SelectMany(r => (r.SubRecipes ?? [])
                    .Where(sr => sr != null && sr.SubRecipeId != r.Id && validRecipeIds.Contains(sr.SubRecipeId))
                    .Select(sr => new RecipeSubRecipe
                    {
                        RecipeId = r.Id,
                        SubRecipeId = sr.SubRecipeId,
                        SubRecipeName = sr.SubRecipeName ?? string.Empty,
                        Quantity = sr.Quantity,
                        WastePercent = sr.WastePercent,
                        UnitCost = sr.UnitCost,
                        Subtotal = sr.Subtotal
                    }))
                .ToList();
            if (subRecipes.Count > 0)
            {
                db.RecipeSubRecipes.AddRange(subRecipes);
                db.SaveChanges();
            }
        }

        var products = source.Products
            .Where(p => p != null)
            .Select(p => new Product
            {
                Id = p.Id,
                BusinessId = businessId,
                Name = p.Name ?? string.Empty,
                Price = p.Price,
                Cost = p.Cost,
                CategoryId = p.CategoryId,
                RecipeId = p.RecipeId,
                IsActive = p.IsActive,
                VatRate = p.VatRate,
                OptionGroups = ProductOptionRules.CloneGroups(p.OptionGroups)
                    .Select(g =>
                    {
                        g.ProductId = p.Id;
                        return g;
                    })
                    .ToList()
            })
            .ToList();
        if (products.Count > 0)
        {
            db.Products.AddRange(products);
            db.SaveChanges();
        }

        InsertInvoicesInTopologicalOrder(db, source.Invoices, businessId, branchId);

        var registers = source.CashRegisters
            .Where(r => r != null)
            .Select(r => new CashRegister
            {
                Id = r.Id,
                BusinessId = businessId,
                BranchId = branchId,
                OpenDate = r.OpenDate,
                InitialAmount = r.InitialAmount,
                FinalAmount = r.FinalAmount,
                IsOpen = r.IsOpen,
                CloseDate = r.CloseDate,
                ExpectedAmount = r.ExpectedAmount
            })
            .ToList();
        if (registers.Count > 0)
        {
            db.CashRegisters.AddRange(registers);
            db.SaveChanges();
        }

        var sales = source.Sales
            .Where(s => s != null)
            .Select(s => new Sale
            {
                Id = s.Id,
                BusinessId = businessId,
                BranchId = branchId,
                CashRegisterId = s.CashRegisterId,
                Date = s.Date,
                CreatedByUserId = s.CreatedByUserId,
                CreatedByUsername = s.CreatedByUsername,
                Status = s.Status,
                CancellationReason = s.CancellationReason,
                CancelledAt = s.CancelledAt,
                CancelledByUserId = s.CancelledByUserId,
                CancelledByUsername = s.CancelledByUsername,
                IsStockConsumptionReliable = s.IsStockConsumptionReliable,
                DiscountType = s.DiscountType,
                DiscountValue = s.DiscountValue,
                DiscountAuthorizedByUserId = s.DiscountAuthorizedByUserId,
                DiscountAuthorizedByUsername = s.DiscountAuthorizedByUsername,
                ClientOperationId = s.ClientOperationId,
                RecordedOffline = s.RecordedOffline,
                ClientRecordedAt = s.ClientRecordedAt,
                ReceiptPrintCount = s.ReceiptPrintCount,
                LastReceiptPrintedAtUtc = s.LastReceiptPrintedAtUtc,
                LastReceiptPrintedByUsername = s.LastReceiptPrintedByUsername,
                Items = (s.Items ?? []).Select((item, idx) => new SaleItem
                {
                    SaleId = s.Id,
                    LineIndex = idx,
                    HasStockConsumptionSnapshot = item.StockConsumption != null,
                    ProductId = item.ProductId,
                    ProductName = item.ProductName ?? string.Empty,
                    Price = item.Price,
                    Quantity = item.Quantity,
                    Notes = item.Notes,
                    SelectedOptionsSummary = item.SelectedOptionsSummary,
                    DiscountType = item.DiscountType,
                    DiscountValue = item.DiscountValue,
                    VatRate = item.VatRate,
                    StockConsumption = item.StockConsumption?.Select(c => new SaleStockConsumption
                    {
                        IngredientId = c.IngredientId,
                        Quantity = c.Quantity,
                        Unit = c.Unit ?? string.Empty
                    }).ToList() ?? new List<SaleStockConsumption>()
                }).ToList(),
                Payments = (s.Payments ?? []).Select(p => new SalePayment
                {
                    SaleId = s.Id,
                    PaymentMethod = p.PaymentMethod,
                    Amount = p.Amount,
                    ReceivedAmount = p.ReceivedAmount
                }).ToList(),
                StockConsumption = s.StockConsumption?.Select(c => new SaleStockConsumption
                {
                    SaleId = s.Id,
                    IngredientId = c.IngredientId,
                    Quantity = c.Quantity,
                    Unit = c.Unit ?? string.Empty
                }).ToList() ?? new List<SaleStockConsumption>()
            })
            .ToList();
        if (sales.Count > 0)
        {
            db.Sales.AddRange(sales);
            db.SaveChanges();
        }

        var refunds = source.SaleRefunds
            .Where(r => r != null)
            .Select(r => new SaleRefund
            {
                Id = r.Id,
                BusinessId = businessId,
                BranchId = branchId,
                SaleId = r.SaleId,
                Date = r.Date,
                UserId = r.UserId,
                Username = r.Username ?? string.Empty,
                Reason = r.Reason ?? string.Empty,
                CashRegisterId = r.CashRegisterId,
                Total = r.Total,
                ClientOperationId = r.ClientOperationId,
                Lines = (r.Lines ?? []).Select(l => new SaleRefundLine
                {
                    SaleRefundId = r.Id,
                    SaleItemIndex = l.SaleItemIndex,
                    Quantity = l.Quantity,
                    Disposition = l.Disposition,
                    Amount = l.Amount
                }).ToList(),
                Payments = (r.Payments ?? []).Select(p => new SaleRefundPayment
                {
                    SaleRefundId = r.Id,
                    PaymentMethod = p.PaymentMethod,
                    Amount = p.Amount
                }).ToList()
            })
            .ToList();
        if (refunds.Count > 0)
        {
            db.SaleRefunds.AddRange(refunds);
            db.SaveChanges();
        }

        var fiscalDocuments = source.FiscalDocuments
            .Where(f => f != null)
            .Select(f => new FiscalDocument
            {
                Id = f.Id,
                BusinessId = businessId,
                BranchId = branchId,
                SaleId = f.SaleId,
                SaleRefundId = f.SaleRefundId,
                DocumentKind = f.DocumentKind,
                VoucherType = f.VoucherType,
                PointOfSale = f.PointOfSale,
                VoucherNumber = f.VoucherNumber,
                Status = f.Status,
                CustomerDocType = f.CustomerDocType,
                CustomerDocNumber = f.CustomerDocNumber ?? "0",
                CustomerName = f.CustomerName ?? "Consumidor Final",
                NetAmount = f.NetAmount,
                VatAmount = f.VatAmount,
                TotalAmount = f.TotalAmount,
                Cae = f.Cae,
                CaeExpiresAt = f.CaeExpiresAt,
                ArcaQrUrl = f.ArcaQrUrl,
                ErrorMessage = f.ErrorMessage,
                AttemptsCount = f.AttemptsCount,
                RequestedByUserId = f.RequestedByUserId,
                RequestedByUsername = f.RequestedByUsername,
                CreatedAtUtc = f.CreatedAtUtc,
                AuthorizedAtUtc = f.AuthorizedAtUtc,
                LastAttemptAtUtc = f.LastAttemptAtUtc,
                ClientOperationId = f.ClientOperationId == Guid.Empty ? Guid.NewGuid() : f.ClientOperationId
            })
            .ToList();
        if (fiscalDocuments.Count > 0)
        {
            db.FiscalDocuments.AddRange(fiscalDocuments);
            db.SaveChanges();
        }

        var cashMovements = source.CashMovements
            .Where(m => m != null)
            .Select(m => new CashMovement
            {
                Id = m.Id,
                BusinessId = businessId,
                BranchId = branchId,
                CashRegisterId = m.CashRegisterId,
                Date = m.Date,
                Type = m.Type,
                Amount = m.Amount,
                SaleId = m.SaleId,
                UserId = m.UserId,
                Username = m.Username,
                Reason = m.Reason,
                ClientOperationId = m.ClientOperationId
            })
            .ToList();
        if (cashMovements.Count > 0)
        {
            db.CashMovements.AddRange(cashMovements);
            db.SaveChanges();
        }

        var cashCounts = source.CashCounts
            .Where(c => c != null)
            .Select(c => new CashCount
            {
                BusinessId = businessId,
                BranchId = branchId,
                CashRegisterId = c.CashRegisterId,
                CountedAt = c.CountedAt,
                UserId = c.UserId,
                Username = c.Username ?? string.Empty,
                ExpectedAmount = c.ExpectedAmount,
                CountedAmount = c.CountedAmount,
                Difference = c.Difference,
                Reason = c.Reason,
                ClientOperationId = c.ClientOperationId,
                Lines = (c.Lines ?? []).Select(l => new CashCountLine
                {
                    Denomination = l.Denomination,
                    Quantity = l.Quantity,
                    Subtotal = l.Subtotal
                }).ToList()
            })
            .ToList();
        if (cashCounts.Count > 0)
        {
            db.CashCounts.AddRange(cashCounts);
            db.SaveChanges();
        }

        var summaries = source.Summaries
            .Where(s => s != null)
            .Select(s => new DailySummary
            {
                BusinessId = businessId,
                BranchId = branchId,
                Date = s.Date,
                TotalSales = s.TotalSales,
                SalesCount = s.SalesCount,
                TopProduct = s.TopProduct ?? string.Empty,
                TopProductQuantity = s.TopProductQuantity,
                InitialCash = s.InitialCash,
                FinalCash = s.FinalCash,
                Difference = s.Difference,
                CashRegisterId = s.CashRegisterId
            })
            .ToList();
        if (summaries.Count > 0)
        {
            db.DailySummaries.AddRange(summaries);
            db.SaveChanges();
        }

        var stockCounts = source.StockCounts
            .Where(c => c != null)
            .Select(c => new StockCount
            {
                Id = c.Id,
                BusinessId = businessId,
                BranchId = branchId,
                Date = c.Date,
                UserId = c.UserId,
                Username = c.Username ?? string.Empty,
                Notes = c.Notes,
                AdjustedLineCount = c.AdjustedLineCount,
                Lines = (c.Lines ?? []).Select(l => new StockCountLine
                {
                    StockCountId = c.Id,
                    IngredientId = l.IngredientId,
                    IngredientName = l.IngredientName ?? string.Empty,
                    Unit = l.Unit ?? string.Empty,
                    ExpectedStock = l.ExpectedStock,
                    CountedStock = l.CountedStock,
                    Difference = l.Difference,
                    Reason = l.Reason
                }).ToList()
            })
            .ToList();
        if (stockCounts.Count > 0)
        {
            db.StockCounts.AddRange(stockCounts);
            db.SaveChanges();
        }

        var stockMovements = source.StockMovements
            .Where(m => m != null)
            .Select(m => new StockMovement
            {
                Id = m.Id,
                BusinessId = businessId,
                BranchId = branchId,
                IngredientId = m.IngredientId,
                Date = m.Date,
                Type = m.Type,
                Quantity = m.Quantity,
                Unit = m.Unit ?? string.Empty,
                PreviousStock = m.PreviousStock,
                ResultingStock = m.ResultingStock,
                Reason = m.Reason,
                WasteCategory = m.WasteCategory,
                UserId = m.UserId,
                Username = m.Username,
                SaleId = m.SaleId,
                RefundId = m.RefundId,
                InvoiceId = m.InvoiceId,
                StockCountId = m.StockCountId
            })
            .ToList();
        if (stockMovements.Count > 0)
        {
            db.StockMovements.AddRange(stockMovements);
            db.SaveChanges();
        }

        if (markWorkspaceInitialized &&
            !db.IdempotencyRecords.AsNoTracking().Any(r => r.BusinessId == businessId && r.OperationScope == WorkspaceInitScope))
        {
            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                BusinessId = businessId,
                BranchId = branchId,
                OperationScope = WorkspaceInitScope,
                ClientOperationId = Guid.Empty,
                PayloadHash = "initialized",
                ResourceId = businessId,
                CreatedAtUtc = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        SyncPostgresIdentitySequencesIfNpgsql(db);
        tx.Commit();
        db.ChangeTracker.Clear();
    }

    private static void InsertInvoicesInTopologicalOrder(
        GastroDbContext db,
        List<Invoice> sourceInvoices,
        int businessId,
        int branchId)
    {
        var remaining = sourceInvoices.Where(i => i != null).OrderBy(i => i.Id).ToList();
        var insertedIds = new HashSet<int>();

        while (remaining.Count > 0)
        {
            var batch = remaining
                .Where(i => !i.ReplacesInvoiceId.HasValue || insertedIds.Contains(i.ReplacesInvoiceId.Value))
                .ToList();
            if (batch.Count == 0)
            {
                // Break cycles or missing historical links cleanly by taking the rest with null link guard.
                batch = remaining.ToList();
            }

            foreach (var inv in batch)
            {
                db.Invoices.Add(new Invoice
                {
                    Id = inv.Id,
                    BusinessId = businessId,
                    BranchId = branchId,
                    Date = inv.Date,
                    SupplierId = inv.SupplierId,
                    InvoiceNumber = inv.InvoiceNumber ?? string.Empty,
                    Notes = inv.Notes ?? string.Empty,
                    Type = inv.Type,
                    Legend = inv.Legend,
                    ContainedVat = inv.ContainedVat,
                    Status = inv.Status,
                    CancelledAt = inv.CancelledAt,
                    CancelledByUserId = inv.CancelledByUserId,
                    CancelledByUsername = inv.CancelledByUsername,
                    CancellationReason = inv.CancellationReason,
                    ReplacesInvoiceId = inv.ReplacesInvoiceId.HasValue && insertedIds.Contains(inv.ReplacesInvoiceId.Value)
                        ? inv.ReplacesInvoiceId
                        : null,
                    Items = (inv.Items ?? []).Select(item => new InvoiceItem
                    {
                        InvoiceId = inv.Id,
                        IngredientId = item.IngredientId,
                        IngredientName = item.IngredientName ?? string.Empty,
                        Quantity = item.Quantity,
                        Unit = item.Unit ?? string.Empty,
                        UnitPrice = item.UnitPrice,
                        VatRate = item.VatRate
                    }).ToList(),
                    OtherTaxes = (inv.OtherTaxes ?? []).Select(t => new InvoiceTax
                    {
                        InvoiceId = inv.Id,
                        Kind = t.Kind,
                        Detail = t.Detail ?? string.Empty,
                        Amount = t.Amount
                    }).ToList()
                });
                insertedIds.Add(inv.Id);
                remaining.Remove(inv);
            }

            db.SaveChanges();
        }
    }

    private static void SyncUsers(GastroDbContext db, List<User> sourceUsers, int businessId, int branchId)
    {
        var validSource = sourceUsers.Where(u => u != null && !string.IsNullOrWhiteSpace(u.Username)).ToList();
        var existingById = db.Users.Where(u => u.BusinessId == businessId).ToDictionary(u => u.Id);

        // First drop sessions and deleted users so username reassignments don't collide on unique normalized usernames.
        var keptIds = validSource.Select(u => u.Id).ToHashSet();
        var deletedIds = existingById.Keys.Where(id => !keptIds.Contains(id)).ToList();
        if (deletedIds.Count > 0)
        {
            db.UserSessions
                .Where(s => s.BusinessId == businessId && deletedIds.Contains(s.UserId))
                .ExecuteDelete();
            db.Users
                .Where(u => u.BusinessId == businessId && deletedIds.Contains(u.Id))
                .ExecuteDelete();
        }

        foreach (var src in validSource)
        {
            var trimmedName = src.Username.Trim();
            if (existingById.TryGetValue(src.Id, out var existing) && !deletedIds.Contains(src.Id))
            {
                existing.Username = trimmedName;
                existing.NormalizedUsername = trimmedName.ToLowerInvariant();
                existing.DisplayName = src.DisplayName ?? string.Empty;
                existing.PasswordHash = src.PasswordHash ?? string.Empty;
                existing.PinHash = src.PinHash;
                existing.Role = src.Role;
                existing.IsActive = src.IsActive;
                existing.DefaultBranchId = src.DefaultBranchId ?? existing.DefaultBranchId ?? branchId;
            }
            else
            {
                db.Users.Add(new User
                {
                    Id = src.Id,
                    BusinessId = businessId,
                    DefaultBranchId = src.DefaultBranchId ?? branchId,
                    Username = trimmedName,
                    NormalizedUsername = trimmedName.ToLowerInvariant(),
                    DisplayName = src.DisplayName ?? string.Empty,
                    PasswordHash = src.PasswordHash ?? string.Empty,
                    PinHash = src.PinHash,
                    Role = src.Role,
                    IsActive = src.IsActive,
                    CreatedAtUtc = src.CreatedAtUtc == default ? DateTime.UtcNow : src.CreatedAtUtc
                });
            }
        }

        db.SaveChanges();
    }

    private static void SyncSuppliers(GastroDbContext db, List<Supplier> sourceSuppliers, int businessId)
    {
        var validSource = sourceSuppliers.Where(s => s != null).ToList();
        var existingById = db.Suppliers.Where(s => s.BusinessId == businessId).ToDictionary(s => s.Id);
        var keptIds = validSource.Select(s => s.Id).ToHashSet();

        // Only delete unreferenced suppliers so sibling-branch invoices referencing a shared supplier never violate FKs.
        var referencedSupplierIds = db.Invoices
            .AsNoTracking()
            .Where(i => i.BusinessId == businessId)
            .Select(i => i.SupplierId)
            .Distinct()
            .ToHashSet();

        var deletableIds = existingById.Keys
            .Where(id => !keptIds.Contains(id) && !referencedSupplierIds.Contains(id))
            .ToList();
        if (deletableIds.Count > 0)
        {
            db.Suppliers
                .Where(s => s.BusinessId == businessId && deletableIds.Contains(s.Id))
                .ExecuteDelete();
        }

        foreach (var src in validSource)
        {
            if (existingById.TryGetValue(src.Id, out var existing) && !deletableIds.Contains(src.Id))
            {
                existing.Name = src.Name ?? string.Empty;
                existing.Cuit = src.Cuit ?? string.Empty;
                existing.TaxCondition = src.TaxCondition;
            }
            else
            {
                db.Suppliers.Add(new Supplier
                {
                    Id = src.Id,
                    BusinessId = businessId,
                    Name = src.Name ?? string.Empty,
                    Cuit = src.Cuit ?? string.Empty,
                    TaxCondition = src.TaxCondition
                });
            }
        }

        db.SaveChanges();
    }

    private static void DeleteTenantOperationalData(
        GastroDbContext db,
        int businessId,
        int branchId,
        bool keepInitMarker,
        bool clearPosCartDrafts,
        bool allBranches)
    {
        if (keepInitMarker)
        {
            db.IdempotencyRecords
                .Where(r => r.BusinessId == businessId && r.OperationScope != WorkspaceInitScope && (allBranches || r.BranchId == branchId))
                .ExecuteDelete();
        }
        else
        {
            db.IdempotencyRecords
                .Where(r => r.BusinessId == businessId && (allBranches || r.BranchId == branchId))
                .ExecuteDelete();
        }

        db.FiscalDocuments.Where(f => f.BusinessId == businessId && (allBranches || f.BranchId == branchId)).ExecuteDelete();
        db.SaleRefunds.Where(r => r.BusinessId == businessId && (allBranches || r.BranchId == branchId)).ExecuteDelete();
        if (clearPosCartDrafts)
        {
            db.PosCartDrafts.Where(d => d.BusinessId == businessId && (allBranches || d.BranchId == branchId)).ExecuteDelete();
        }
        db.CashCounts.Where(c => c.BusinessId == businessId && (allBranches || c.BranchId == branchId)).ExecuteDelete();
        db.DailySummaries.Where(s => s.BusinessId == businessId && (allBranches || s.BranchId == branchId)).ExecuteDelete();
        db.CashMovements.Where(m => m.BusinessId == businessId && (allBranches || m.BranchId == branchId)).ExecuteDelete();
        db.Sales.Where(s => s.BusinessId == businessId && (allBranches || s.BranchId == branchId)).ExecuteDelete();
        db.CashRegisters.Where(r => r.BusinessId == businessId && (allBranches || r.BranchId == branchId)).ExecuteDelete();
        db.StockCounts.Where(c => c.BusinessId == businessId && (allBranches || c.BranchId == branchId)).ExecuteDelete();
        db.StockMovements.Where(m => m.BusinessId == businessId && (allBranches || m.BranchId == branchId)).ExecuteDelete();
        db.Invoices
            .Where(i => i.BusinessId == businessId && (allBranches || i.BranchId == branchId) && i.ReplacesInvoiceId != null)
            .ExecuteUpdate(setters => setters.SetProperty(i => i.ReplacesInvoiceId, (int?)null));
        db.Invoices.Where(i => i.BusinessId == businessId && (allBranches || i.BranchId == branchId)).ExecuteDelete();
        db.Products.Where(p => p.BusinessId == businessId).ExecuteDelete();
        var businessRecipeIds = db.Recipes.Where(r => r.BusinessId == businessId).Select(r => r.Id);
        db.RecipeSubRecipes.Where(sr => businessRecipeIds.Contains(sr.RecipeId)).ExecuteDelete();
        db.Recipes.Where(r => r.BusinessId == businessId).ExecuteDelete();
        db.ProductCategories.Where(c => c.BusinessId == businessId).ExecuteDelete();
        if (allBranches)
        {
            db.Suppliers.Where(s => s.BusinessId == businessId).ExecuteDelete();
        }
        db.Ingredients.Where(i => i.BusinessId == businessId && (allBranches || i.BranchId == branchId)).ExecuteDelete();
    }

    private static void SyncPostgresIdentitySequencesIfNpgsql(GastroDbContext db)
    {
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) != true)
        {
            return;
        }

        string[] tables =
        [
            "Users", "ProductCategories", "Products", "ProductOptionGroups", "ProductOptionItems",
            "Recipes", "RecipeIngredients", "RecipeSubRecipes",
            "Ingredients", "StockMovements", "StockCounts", "StockCountLines",
            "Suppliers", "Invoices", "InvoiceItems", "InvoiceTaxes",
            "IdempotencyRecords", "CashRegisters", "CashMovements", "CashCounts", "CashCountLines",
            "DailySummaries", "Sales", "SaleItems", "SalePayments", "SaleStockConsumptions",
            "SaleRefunds", "SaleRefundLines", "SaleRefundPayments",
            "PosCartDrafts", "PosCartDraftLines", "FiscalDocuments"
        ];

        foreach (var table in tables)
        {
            var sql = $"SELECT setval(pg_get_serial_sequence('\"{table}\"', 'Id'), COALESCE((SELECT MAX(\"Id\") FROM \"{table}\"), 1), (SELECT COUNT(*) > 0 FROM \"{table}\"));";
            db.Database.ExecuteSqlRaw(sql);
        }
    }

    private static void Hydrate(
        GastroDbContext db,
        DataStorageService storage,
        int businessId,
        int branchId)
    {
        var business = db.Businesses
            .AsNoTracking()
            .FirstOrDefault(b => b.Id == businessId);

        var users = db.Users.AsNoTracking()
            .Where(u => u.BusinessId == businessId)
            .OrderBy(u => u.Id)
            .ToList();

        var categories = db.ProductCategories.AsNoTracking()
            .Where(c => c.BusinessId == businessId)
            .OrderBy(c => c.Id)
            .ToList();

        var products = db.Products.AsNoTracking()
            .Include(p => p.OptionGroups.OrderBy(g => g.SortOrder))
                .ThenInclude(g => g.Options.OrderBy(o => o.SortOrder))
            .Where(p => p.BusinessId == businessId)
            .OrderBy(p => p.Id)
            .ToList();

        var ingredients = db.Ingredients.AsNoTracking()
            .Where(i => i.BusinessId == businessId && i.BranchId == branchId)
            .OrderBy(i => i.Id)
            .ToList();

        var suppliers = db.Suppliers.AsNoTracking()
            .Where(s => s.BusinessId == businessId)
            .OrderBy(s => s.Id)
            .ToList();

        var recipes = db.Recipes.AsNoTracking()
            .Include(r => r.Ingredients)
            .Include(r => r.SubRecipes)
            .Where(r => r.BusinessId == businessId)
            .OrderBy(r => r.Id)
            .ToList();

        var invoices = db.Invoices.AsNoTracking()
            .Include(i => i.Items)
            .Include(i => i.OtherTaxes)
            .Where(i => i.BusinessId == businessId && i.BranchId == branchId)
            .OrderBy(i => i.Id)
            .ToList();

        var stockMovements = db.StockMovements.AsNoTracking()
            .Where(m => m.BusinessId == businessId && m.BranchId == branchId)
            .OrderBy(m => m.Id)
            .ToList();

        var stockCounts = db.StockCounts.AsNoTracking()
            .Include(c => c.Lines)
            .Where(c => c.BusinessId == businessId && c.BranchId == branchId)
            .OrderBy(c => c.Id)
            .ToList();

        var cashRegisters = db.CashRegisters.AsNoTracking()
            .Where(r => r.BusinessId == businessId && r.BranchId == branchId)
            .OrderBy(r => r.Id)
            .ToList();

        var cashMovements = db.CashMovements.AsNoTracking()
            .Where(m => m.BusinessId == businessId && m.BranchId == branchId)
            .OrderBy(m => m.Id)
            .ToList();

        var cashCounts = db.CashCounts.AsNoTracking()
            .Include(c => c.Lines)
            .Where(c => c.BusinessId == businessId && c.BranchId == branchId)
            .OrderBy(c => c.CashRegisterId)
            .ToList();

        var summaries = db.DailySummaries.AsNoTracking()
            .Where(s => s.BusinessId == businessId && s.BranchId == branchId)
            .OrderBy(s => s.Date)
            .ToList();

        var sales = db.Sales.AsNoTracking()
            .Include(s => s.Items.OrderBy(i => i.LineIndex))
                .ThenInclude(i => i.StockConsumption)
            .Include(s => s.Payments)
            .Include(s => s.StockConsumption)
            .Where(s => s.BusinessId == businessId && s.BranchId == branchId)
            .OrderBy(s => s.Id)
            .ToList();

        foreach (var sale in sales)
        {
            PostgresSalesAndCashStore.NormalizeLoadedSaleSnapshots(sale);
        }

        var saleRefunds = db.SaleRefunds.AsNoTracking()
            .Include(r => r.Lines)
            .Include(r => r.Payments)
            .Where(r => r.BusinessId == businessId && r.BranchId == branchId)
            .OrderBy(r => r.Id)
            .ToList();

        var fiscalDocuments = db.FiscalDocuments.AsNoTracking()
            .Where(f => f.BusinessId == businessId && f.BranchId == branchId)
            .OrderBy(f => f.Id)
            .ToList();

        var currentRegisterId = cashRegisters.FirstOrDefault(r => r.IsOpen)?.Id
            ?? cashRegisters.OrderByDescending(r => r.OpenDate).ThenByDescending(r => r.Id).FirstOrDefault()?.Id;

        storage.HydrateFromWorkspace(
            products,
            categories,
            sales,
            saleRefunds,
            stockMovements,
            stockCounts,
            cashRegisters,
            cashMovements,
            cashCounts,
            currentRegisterId,
            summaries,
            users,
            ingredients,
            suppliers,
            invoices,
            recipes,
            new BusinessSettings
            {
                TaxCondition = business?.TaxCondition,
                Operational = BusinessSettingsService.DeserializeOperationalSettings(business?.OperationalSettingsJson)
            },
            fiscalDocuments);
    }

    private static async Task HydrateAsync(
        GastroDbContext db,
        DataStorageService storage,
        int businessId,
        int branchId,
        CancellationToken cancellationToken)
    {
        var business = await db.Businesses
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == businessId, cancellationToken);

        var users = await db.Users.AsNoTracking()
            .Where(u => u.BusinessId == businessId)
            .OrderBy(u => u.Id)
            .ToListAsync(cancellationToken);

        var categories = await db.ProductCategories.AsNoTracking()
            .Where(c => c.BusinessId == businessId)
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken);

        var products = await db.Products.AsNoTracking()
            .Include(p => p.OptionGroups.OrderBy(g => g.SortOrder))
                .ThenInclude(g => g.Options.OrderBy(o => o.SortOrder))
            .Where(p => p.BusinessId == businessId)
            .OrderBy(p => p.Id)
            .ToListAsync(cancellationToken);

        var ingredients = await db.Ingredients.AsNoTracking()
            .Where(i => i.BusinessId == businessId && i.BranchId == branchId)
            .OrderBy(i => i.Id)
            .ToListAsync(cancellationToken);

        var suppliers = await db.Suppliers.AsNoTracking()
            .Where(s => s.BusinessId == businessId)
            .OrderBy(s => s.Id)
            .ToListAsync(cancellationToken);

        var recipes = await db.Recipes.AsNoTracking()
            .Include(r => r.Ingredients)
            .Include(r => r.SubRecipes)
            .Where(r => r.BusinessId == businessId)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

        var invoices = await db.Invoices.AsNoTracking()
            .Include(i => i.Items)
            .Include(i => i.OtherTaxes)
            .Where(i => i.BusinessId == businessId && i.BranchId == branchId)
            .OrderBy(i => i.Id)
            .ToListAsync(cancellationToken);

        var stockMovements = await db.StockMovements.AsNoTracking()
            .Where(m => m.BusinessId == businessId && m.BranchId == branchId)
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken);

        var stockCounts = await db.StockCounts.AsNoTracking()
            .Include(c => c.Lines)
            .Where(c => c.BusinessId == businessId && c.BranchId == branchId)
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken);

        var cashRegisters = await db.CashRegisters.AsNoTracking()
            .Where(r => r.BusinessId == businessId && r.BranchId == branchId)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

        var cashMovements = await db.CashMovements.AsNoTracking()
            .Where(m => m.BusinessId == businessId && m.BranchId == branchId)
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken);

        var cashCounts = await db.CashCounts.AsNoTracking()
            .Include(c => c.Lines)
            .Where(c => c.BusinessId == businessId && c.BranchId == branchId)
            .OrderBy(c => c.CashRegisterId)
            .ToListAsync(cancellationToken);

        var summaries = await db.DailySummaries.AsNoTracking()
            .Where(s => s.BusinessId == businessId && s.BranchId == branchId)
            .OrderBy(s => s.Date)
            .ToListAsync(cancellationToken);

        var sales = await db.Sales.AsNoTracking()
            .Include(s => s.Items.OrderBy(i => i.LineIndex))
                .ThenInclude(i => i.StockConsumption)
            .Include(s => s.Payments)
            .Include(s => s.StockConsumption)
            .Where(s => s.BusinessId == businessId && s.BranchId == branchId)
            .OrderBy(s => s.Id)
            .ToListAsync(cancellationToken);

        foreach (var sale in sales)
        {
            PostgresSalesAndCashStore.NormalizeLoadedSaleSnapshots(sale);
        }

        var saleRefunds = await db.SaleRefunds.AsNoTracking()
            .Include(r => r.Lines)
            .Include(r => r.Payments)
            .Where(r => r.BusinessId == businessId && r.BranchId == branchId)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

        var fiscalDocuments = await db.FiscalDocuments.AsNoTracking()
            .Where(f => f.BusinessId == businessId && f.BranchId == branchId)
            .OrderBy(f => f.Id)
            .ToListAsync(cancellationToken);

        var currentRegisterId = cashRegisters.FirstOrDefault(r => r.IsOpen)?.Id
            ?? cashRegisters.OrderByDescending(r => r.OpenDate).ThenByDescending(r => r.Id).FirstOrDefault()?.Id;

        storage.HydrateFromWorkspace(
            products,
            categories,
            sales,
            saleRefunds,
            stockMovements,
            stockCounts,
            cashRegisters,
            cashMovements,
            cashCounts,
            currentRegisterId,
            summaries,
            users,
            ingredients,
            suppliers,
            invoices,
            recipes,
            new BusinessSettings
            {
                TaxCondition = business?.TaxCondition,
                Operational = BusinessSettingsService.DeserializeOperationalSettings(business?.OperationalSettingsJson)
            },
            fiscalDocuments);
    }
}
