using System.Text.Json;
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
    private readonly Lazy<WorkspaceFingerprint> _fingerprint;

    public PostgresWorkspaceBridge(IDbContextFactory<GastroDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
        _fingerprint = new Lazy<WorkspaceFingerprint>(() =>
        {
            using var db = _dbFactory.CreateDbContext();
            return new WorkspaceFingerprint(db.Model);
        });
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
        MarkStored(storage, businessId, branchId);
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
        MarkStored(storage, businessId, branchId);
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
        var highest = StoredMaxIds(db);
        // The rows of a backup may no longer exist, but it needs their identifiers to come back.
        foreach (var json in db.WorkspaceBackups.AsNoTracking().Select(b => b.MaxIdsJson).ToList())
            foreach (var (key, id) in JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? [])
                highest[key] = Math.Max(highest.GetValueOrDefault(key), id);
        return highest;
    }

    private static Dictionary<string, int> StoredMaxIds(GastroDbContext db)
    {
        return new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["Products"] = db.Products.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["ProductCategories"] = db.ProductCategories.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Sales"] = db.Sales.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["SaleRefunds"] = db.SaleRefunds.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["StockMovements"] = db.StockMovements.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["StockCounts"] = db.StockCounts.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["CashRegisters"] = db.CashRegisters.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["ProductionOrders"] = db.ProductionOrders.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["AccountPayments"] = db.AccountPayments.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["CashMovements"] = db.CashMovements.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Users"] = db.Users.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Ingredients"] = db.Ingredients.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Suppliers"] = db.Suppliers.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Invoices"] = db.Invoices.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["Recipes"] = db.Recipes.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0,
            ["FiscalDocuments"] = db.FiscalDocuments.AsNoTracking().Select(x => (int?)x.Id).Max() ?? 0
        };
    }

    /// <summary>Declares that the database now holds exactly what the workspace has in memory.</summary>
    internal void MarkStored(DataStorageService storage, int businessId, int branchId) =>
        storage.StoredState = WorkspaceBaseline.Capture(storage, _fingerprint.Value, businessId, branchId);

    /// <summary>
    /// Stores what changed since the workspace was loaded or last saved. If it fails, nothing is stored and the
    /// changes stay pending for the next save.
    /// </summary>
    public bool CanConnect()
    {
        using var db = _dbFactory.CreateDbContext();
        return db.Database.CanConnect();
    }

    public void SyncSnapshot(DataStorageService storage, int businessId, int branchId)
    {
        ArgumentNullException.ThrowIfNull(storage);

        // Lock hierarchy: always acquire storage.SyncRoot before _syncLock (matches StockCountService -> SaveToFile).
        lock (storage.SyncRoot)
        {
            if (storage.StoredState is { } stored && stored.IsFor(businessId, branchId))
            {
                var changes = WorkspaceChanges.Detect(storage, stored, _fingerprint.Value);
                if (!changes.Any)
                {
                    return;
                }

                lock (_syncLock)
                {
                    using var db = _dbFactory.CreateDbContext();
                    new WorkspaceChangeWriter(db, storage, businessId, branchId).Write(changes);
                }

                changes.MarkStored(stored);
                return;
            }

            // Not loaded from this tenant, so there is nothing to compare against: replace its data completely.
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
                using var tx = db.Database.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);

                if (SupportsBackups(db)) AddBackup(db, businessId, keptAdmin.Username, BackupReason.BeforeReset);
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

    // ---- Copies to go back after a mistake ----

    private static bool SupportsBackups(GastroDbContext db) => db.Database.IsNpgsql();

    public IReadOnlyList<BackupInfo> GetBackups(int businessId)
    {
        using var db = _dbFactory.CreateDbContext();
        return db.WorkspaceBackups.AsNoTracking().Where(b => b.BusinessId == businessId).OrderByDescending(b => b.Id)
            .Select(b => new BackupInfo(b.Id, b.CreatedAtUtc, b.CreatedBy, b.Reason, b.Products, b.Sales, b.Content.Length)).ToList();
    }

    public void CreateBackup(int businessId, string createdBy)
    {
        using var db = _dbFactory.CreateDbContext();
        if (!SupportsBackups(db)) throw new InvalidOperationException("Las copias de seguridad requieren PostgreSQL.");
        // Every table is read as it was at the same moment.
        using var tx = db.Database.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        AddBackup(db, businessId, createdBy, BackupReason.Manual);
        tx.Commit();
    }

    /// <summary>Replaces everything the business has with a copy, and stores first how it is now.</summary>
    public void RestoreBackup(DataStorageService storage, int businessId, int branchId, int backupId, User admin)
    {
        lock (storage.SyncRoot)
        {
            lock (_syncLock)
            {
                using var db = _dbFactory.CreateDbContext();
                using (var tx = db.Database.BeginTransaction(System.Data.IsolationLevel.RepeatableRead))
                {
                    var content = db.WorkspaceBackups.AsNoTracking().Where(b => b.Id == backupId && b.BusinessId == businessId).Select(b => b.Content).FirstOrDefault()
                        ?? throw new InvalidOperationException("Esa copia ya no existe.");
                    AddBackup(db, businessId, admin.Username, BackupReason.BeforeRestore);
                    DeleteTenantOperationalData(db, businessId, branchId, keepInitMarker: true, clearPosCartDrafts: true, allBranches: true);
                    TenantSnapshot.Restore(db, businessId, content);
                    tx.Commit();
                }

                Hydrate(db, storage, businessId, branchId);
                MarkStored(storage, businessId, branchId);
            }
        }
    }

    private static void AddBackup(GastroDbContext db, int businessId, string createdBy, BackupReason reason)
    {
        db.WorkspaceBackups.Add(new WorkspaceBackup
        {
            BusinessId = businessId, CreatedAtUtc = DateTime.UtcNow, CreatedBy = createdBy, Reason = reason,
            Products = db.Products.Count(p => p.BusinessId == businessId), Sales = db.Sales.Count(x => x.BusinessId == businessId),
            MaxIdsJson = JsonSerializer.Serialize(StoredMaxIds(db)), Content = TenantSnapshot.Capture(db, businessId)
        });
        db.SaveChanges();
        var kept = db.WorkspaceBackups.Where(b => b.BusinessId == businessId).OrderByDescending(b => b.Id).Take(WorkspaceBackup.MaxPerBusiness).Select(b => b.Id).ToList();
        db.WorkspaceBackups.Where(b => b.BusinessId == businessId && !kept.Contains(b.Id)).ExecuteDelete();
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
            .Select(c => WorkspaceSnapshotMapper.ToCategory(c, businessId))
            .ToList();
        if (categories.Count > 0)
        {
            db.ProductCategories.AddRange(categories);
            db.SaveChanges();
        }

        var ingredients = source.Ingredients
            .Where(i => i != null)
            .Select(i => WorkspaceSnapshotMapper.ToIngredient(i, businessId, branchId))
            .ToList();
        if (ingredients.Count > 0)
        {
            db.Ingredients.AddRange(ingredients);
            db.SaveChanges();
        }

        SyncSuppliers(db, source.Suppliers, businessId);

        var recipes = source.Recipes
            .Where(r => r != null)
            .Select(r => WorkspaceSnapshotMapper.ToRecipe(r, businessId))
            .ToList();
        if (recipes.Count > 0)
        {
            db.Recipes.AddRange(recipes);
            db.SaveChanges();

            var validRecipeIds = recipes.Select(r => r.Id).ToHashSet();
            var subRecipes = source.Recipes
                .Where(r => r != null)
                .SelectMany(r => WorkspaceSnapshotMapper.ToSubRecipes(r, validRecipeIds))
                .ToList();
            if (subRecipes.Count > 0)
            {
                db.RecipeSubRecipes.AddRange(subRecipes);
                db.SaveChanges();
            }
        }

        var products = source.Products
            .Where(p => p != null)
            .Select(p => WorkspaceSnapshotMapper.ToProduct(p, businessId))
            .ToList();
        if (products.Count > 0)
        {
            db.Products.AddRange(products);
            db.SaveChanges();
        }

        InsertInvoicesInTopologicalOrder(db, source.Invoices, businessId, branchId);

        var registers = source.CashRegisters
            .Where(r => r != null)
            .Select(r => WorkspaceSnapshotMapper.ToCashRegister(r, businessId, branchId))
            .ToList();
        if (registers.Count > 0)
        {
            db.CashRegisters.AddRange(registers);
            db.SaveChanges();
        }

        var sales = source.Sales
            .Where(s => s != null)
            .Select(s => WorkspaceSnapshotMapper.ToSale(s, businessId, branchId))
            .ToList();
        if (sales.Count > 0)
        {
            db.Sales.AddRange(sales);
            db.SaveChanges();
        }

        var refunds = source.SaleRefunds
            .Where(r => r != null)
            .Select(r => WorkspaceSnapshotMapper.ToSaleRefund(r, businessId, branchId))
            .ToList();
        if (refunds.Count > 0)
        {
            db.SaleRefunds.AddRange(refunds);
            db.SaveChanges();
        }

        var fiscalDocuments = source.FiscalDocuments
            .Where(f => f != null)
            .Select(f => WorkspaceSnapshotMapper.ToFiscalDocument(f, businessId, branchId))
            .ToList();
        if (fiscalDocuments.Count > 0)
        {
            db.FiscalDocuments.AddRange(fiscalDocuments);
            db.SaveChanges();
        }

        var accountPayments = source.AccountPayments
            .Select(p => WorkspaceSnapshotMapper.ToAccountPayment(p, businessId, branchId))
            .ToList();
        if (accountPayments.Count > 0)
        {
            db.AccountPayments.AddRange(accountPayments);
            db.SaveChanges();
        }

        var productionOrders = source.ProductionOrders
            .Select(o => WorkspaceSnapshotMapper.ToProductionOrder(o, businessId, branchId))
            .ToList();
        if (productionOrders.Count > 0)
        {
            db.ProductionOrders.AddRange(productionOrders);
            db.SaveChanges();
        }

        var cashMovements = source.CashMovements
            .Where(m => m != null)
            .Select(m => WorkspaceSnapshotMapper.ToCashMovement(m, businessId, branchId))
            .ToList();
        if (cashMovements.Count > 0)
        {
            db.CashMovements.AddRange(cashMovements);
            db.SaveChanges();
        }

        var cashCounts = source.CashCounts
            .Where(c => c != null)
            .Select(c => WorkspaceSnapshotMapper.ToCashCount(c, businessId, branchId))
            .ToList();
        if (cashCounts.Count > 0)
        {
            db.CashCounts.AddRange(cashCounts);
            db.SaveChanges();
        }

        var summaries = source.Summaries
            .Where(s => s != null)
            .Select(s => WorkspaceSnapshotMapper.ToDailySummary(s, businessId, branchId))
            .ToList();
        if (summaries.Count > 0)
        {
            db.DailySummaries.AddRange(summaries);
            db.SaveChanges();
        }

        var stockCounts = source.StockCounts
            .Where(c => c != null)
            .Select(c => WorkspaceSnapshotMapper.ToStockCount(c, businessId, branchId))
            .ToList();
        if (stockCounts.Count > 0)
        {
            db.StockCounts.AddRange(stockCounts);
            db.SaveChanges();
        }

        var stockMovements = source.StockMovements
            .Where(m => m != null)
            .Select(m => WorkspaceSnapshotMapper.ToStockMovement(m, businessId, branchId))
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
                db.Invoices.Add(WorkspaceSnapshotMapper.ToInvoice(inv, businessId, branchId, insertedIds));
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
            if (existingById.TryGetValue(src.Id, out var existing) && !deletedIds.Contains(src.Id))
            {
                WorkspaceSnapshotMapper.ApplyUser(existing, src, branchId);
            }
            else
            {
                db.Users.Add(WorkspaceSnapshotMapper.ToUser(src, businessId, branchId));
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
                db.Suppliers.Add(WorkspaceSnapshotMapper.ToSupplier(src, businessId));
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
            db.Orders.Where(o => o.BusinessId == businessId && (allBranches || o.BranchId == branchId)).ExecuteDelete();
            db.TableAccounts.Where(a => a.BusinessId == businessId && (allBranches || a.BranchId == branchId)).ExecuteDelete();
            db.Expenses.Where(e => e.BusinessId == businessId && (allBranches || e.BranchId == branchId)).ExecuteDelete();
            if (allBranches) db.Customers.Where(c => c.BusinessId == businessId).ExecuteDelete();
        }
        db.CashCounts.Where(c => c.BusinessId == businessId && (allBranches || c.BranchId == branchId)).ExecuteDelete();
        db.DailySummaries.Where(s => s.BusinessId == businessId && (allBranches || s.BranchId == branchId)).ExecuteDelete();
        db.ProductionOrders.Where(o => o.BusinessId == businessId && (allBranches || o.BranchId == branchId)).ExecuteDelete();
        db.AccountPayments.Where(p => p.BusinessId == businessId && (allBranches || p.BranchId == branchId)).ExecuteDelete();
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
            "IdempotencyRecords", "CashRegisters", "AccountPayments", "ProductionOrders", "CashMovements", "CashCounts", "CashCountLines",
            "DailySummaries", "Sales", "SaleItems", "SalePayments", "SaleStockConsumptions",
            "SaleRefunds", "SaleRefundLines", "SaleRefundPayments",
            "PosCartDrafts", "PosCartDraftLines", "FiscalDocuments"
        ];

        // Never backwards: a backup may need the identifiers of rows that were deleted.
        foreach (var table in tables)
        {
            var sql = $"SELECT setval(pg_get_serial_sequence('\"{table}\"', 'Id'), GREATEST((SELECT MAX(\"Id\") FROM \"{table}\"), pg_sequence_last_value(pg_get_serial_sequence('\"{table}\"', 'Id')::regclass), 1), (SELECT COUNT(*) > 0 FROM \"{table}\") OR pg_sequence_last_value(pg_get_serial_sequence('\"{table}\"', 'Id')::regclass) IS NOT NULL);";
            db.Database.ExecuteSqlRaw(sql);
        }
    }

    // Child rows are read by Id because that is the order they had in memory; without it PostgreSQL returns any order.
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
            .Include(r => r.Ingredients.OrderBy(x => x.Id))
            .Include(r => r.SubRecipes.OrderBy(x => x.Id))
            .Where(r => r.BusinessId == businessId)
            .OrderBy(r => r.Id)
            .ToList();

        var invoices = db.Invoices.AsNoTracking()
            .Include(i => i.Items.OrderBy(x => x.Id))
            .Include(i => i.OtherTaxes.OrderBy(x => x.Id))
            .Where(i => i.BusinessId == businessId && i.BranchId == branchId)
            .OrderBy(i => i.Id)
            .ToList();

        var stockMovements = db.StockMovements.AsNoTracking()
            .Where(m => m.BusinessId == businessId && m.BranchId == branchId)
            .OrderBy(m => m.Id)
            .ToList();

        var stockCounts = db.StockCounts.AsNoTracking()
            .Include(c => c.Lines.OrderBy(x => x.Id))
            .Where(c => c.BusinessId == businessId && c.BranchId == branchId)
            .OrderBy(c => c.Id)
            .ToList();

        var cashRegisters = db.CashRegisters.AsNoTracking()
            .Where(r => r.BusinessId == businessId && r.BranchId == branchId)
            .OrderBy(r => r.Id)
            .ToList();

        var productionOrders = db.ProductionOrders.AsNoTracking()
            .Where(o => o.BusinessId == businessId && o.BranchId == branchId)
            .OrderBy(o => o.Id)
            .ToList();

        var accountPayments = db.AccountPayments.AsNoTracking()
            .Where(p => p.BusinessId == businessId && p.BranchId == branchId)
            .OrderBy(p => p.Id)
            .ToList();

        var cashMovements = db.CashMovements.AsNoTracking()
            .Where(m => m.BusinessId == businessId && m.BranchId == branchId)
            .OrderBy(m => m.Id)
            .ToList();

        var cashCounts = db.CashCounts.AsNoTracking()
            .Include(c => c.Lines.OrderBy(x => x.Id))
            .Where(c => c.BusinessId == businessId && c.BranchId == branchId)
            .OrderBy(c => c.CashRegisterId)
            .ToList();

        var summaries = db.DailySummaries.AsNoTracking()
            .Where(s => s.BusinessId == businessId && s.BranchId == branchId)
            .OrderBy(s => s.Date)
            .ToList();

        var sales = db.Sales.AsNoTracking()
            .Include(s => s.Items.OrderBy(i => i.LineIndex))
                .ThenInclude(i => i.StockConsumption!.OrderBy(x => x.Id))
            .Include(s => s.Payments.OrderBy(x => x.Id))
            .Include(s => s.StockConsumption!.OrderBy(x => x.Id))
            .Where(s => s.BusinessId == businessId && s.BranchId == branchId)
            .OrderBy(s => s.Id)
            .ToList();

        foreach (var sale in sales)
        {
            PostgresSalesAndCashStore.NormalizeLoadedSaleSnapshots(sale);
        }

        var saleRefunds = db.SaleRefunds.AsNoTracking()
            .Include(r => r.Lines.OrderBy(x => x.Id))
            .Include(r => r.Payments.OrderBy(x => x.Id))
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
            fiscalDocuments,
            accountPayments,
            productionOrders);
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
            .Include(r => r.Ingredients.OrderBy(x => x.Id))
            .Include(r => r.SubRecipes.OrderBy(x => x.Id))
            .Where(r => r.BusinessId == businessId)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

        var invoices = await db.Invoices.AsNoTracking()
            .Include(i => i.Items.OrderBy(x => x.Id))
            .Include(i => i.OtherTaxes.OrderBy(x => x.Id))
            .Where(i => i.BusinessId == businessId && i.BranchId == branchId)
            .OrderBy(i => i.Id)
            .ToListAsync(cancellationToken);

        var stockMovements = await db.StockMovements.AsNoTracking()
            .Where(m => m.BusinessId == businessId && m.BranchId == branchId)
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken);

        var stockCounts = await db.StockCounts.AsNoTracking()
            .Include(c => c.Lines.OrderBy(x => x.Id))
            .Where(c => c.BusinessId == businessId && c.BranchId == branchId)
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken);

        var cashRegisters = await db.CashRegisters.AsNoTracking()
            .Where(r => r.BusinessId == businessId && r.BranchId == branchId)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

        var productionOrders = await db.ProductionOrders.AsNoTracking()
            .Where(o => o.BusinessId == businessId && o.BranchId == branchId)
            .OrderBy(o => o.Id)
            .ToListAsync(cancellationToken);

        var accountPayments = await db.AccountPayments.AsNoTracking()
            .Where(p => p.BusinessId == businessId && p.BranchId == branchId)
            .OrderBy(p => p.Id)
            .ToListAsync(cancellationToken);

        var cashMovements = await db.CashMovements.AsNoTracking()
            .Where(m => m.BusinessId == businessId && m.BranchId == branchId)
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken);

        var cashCounts = await db.CashCounts.AsNoTracking()
            .Include(c => c.Lines.OrderBy(x => x.Id))
            .Where(c => c.BusinessId == businessId && c.BranchId == branchId)
            .OrderBy(c => c.CashRegisterId)
            .ToListAsync(cancellationToken);

        var summaries = await db.DailySummaries.AsNoTracking()
            .Where(s => s.BusinessId == businessId && s.BranchId == branchId)
            .OrderBy(s => s.Date)
            .ToListAsync(cancellationToken);

        var sales = await db.Sales.AsNoTracking()
            .Include(s => s.Items.OrderBy(i => i.LineIndex))
                .ThenInclude(i => i.StockConsumption!.OrderBy(x => x.Id))
            .Include(s => s.Payments.OrderBy(x => x.Id))
            .Include(s => s.StockConsumption!.OrderBy(x => x.Id))
            .Where(s => s.BusinessId == businessId && s.BranchId == branchId)
            .OrderBy(s => s.Id)
            .ToListAsync(cancellationToken);

        foreach (var sale in sales)
        {
            PostgresSalesAndCashStore.NormalizeLoadedSaleSnapshots(sale);
        }

        var saleRefunds = await db.SaleRefunds.AsNoTracking()
            .Include(r => r.Lines.OrderBy(x => x.Id))
            .Include(r => r.Payments.OrderBy(x => x.Id))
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
            fiscalDocuments,
            accountPayments,
            productionOrders);
    }
}
