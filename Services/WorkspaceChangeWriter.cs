using System.Collections;
using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace GastroApp.Services;

/// <summary>
/// Stores only the changed records of a workspace. Each one is matched against its current row, so saving again after a
/// failure (or after a commit whose confirmation was lost) neither duplicates nor drops anything.
/// </summary>
internal sealed class WorkspaceChangeWriter(GastroDbContext db, DataStorageService source, int businessId, int branchId)
{
    private readonly Dictionary<string, int> _insertedIds = new(StringComparer.Ordinal);
    private readonly List<Action> _generatedIdAssignments = [];

    public void Write(WorkspaceChanges changes)
    {
        using var tx = db.Database.BeginTransaction();

        StageSettings(changes.Settings);
        DetachReferencesToRemoved(changes);
        var sharedSuppliers = SuppliersUsedByOtherBranches(changes.Suppliers.RemovedIds);
        ReleaseUniqueNames(changes, sharedSuppliers);

        // EF orders the statements by foreign key and unique index, so everything is staged first and saved once.
        var recipeIds = source.Recipes.Where(r => r != null).Select(r => r.Id).ToHashSet();
        var invoiceIds = source.Invoices.Where(i => i != null).Select(i => i.Id).ToHashSet();
        Upsert(changes.Users, u => u.Id, u => WorkspaceSnapshotMapper.ToUser(u, businessId, branchId),
            (stored, user) => WorkspaceSnapshotMapper.ApplyUser(stored, user, branchId));
        Upsert(changes.Categories, c => c.Id, c => WorkspaceSnapshotMapper.ToCategory(c, businessId));
        Upsert(changes.Ingredients, i => i.Id, i => WorkspaceSnapshotMapper.ToIngredient(i, businessId, branchId));
        Upsert(changes.Suppliers, s => s.Id, s => WorkspaceSnapshotMapper.ToSupplier(s, businessId));
        Upsert(changes.Recipes, r => r.Id, r =>
        {
            var row = WorkspaceSnapshotMapper.ToRecipe(r, businessId);
            row.SubRecipes = WorkspaceSnapshotMapper.ToSubRecipes(r, recipeIds).ToList();
            return row;
        });
        Upsert(changes.Products, p => p.Id, p => WorkspaceSnapshotMapper.ToProduct(p, businessId));
        Upsert(changes.Invoices, i => i.Id, i => WorkspaceSnapshotMapper.ToInvoice(i, businessId, branchId, invoiceIds));
        Upsert(changes.CashRegisters, r => r.Id, r => WorkspaceSnapshotMapper.ToCashRegister(r, businessId, branchId));
        Upsert(changes.Sales, s => s.Id, s => WorkspaceSnapshotMapper.ToSale(s, businessId, branchId));
        Upsert(changes.SaleRefunds, r => r.Id, r => WorkspaceSnapshotMapper.ToSaleRefund(r, businessId, branchId));
        Upsert(changes.FiscalDocuments, f => f.Id, f => WorkspaceSnapshotMapper.ToFiscalDocument(f, businessId, branchId));
        Upsert(changes.AccountPayments, p => p.Id, p => WorkspaceSnapshotMapper.ToAccountPayment(p, businessId, branchId));
        Upsert(changes.CashMovements, m => m.Id, m => WorkspaceSnapshotMapper.ToCashMovement(m, businessId, branchId));
        Upsert(AssignKnownId(changes.CashCounts.Changed, c => c.Id, (c, id) => c.Id = id, FindStoredCashCount), c => c.Id,
            c =>
            {
                var row = WorkspaceSnapshotMapper.ToCashCount(c, businessId, branchId);
                row.Id = c.Id;
                return row;
            },
            onInserted: (row, c) => c.Id = row.Id);
        Upsert(AssignKnownId(changes.Summaries.Changed, s => s.Id, (s, id) => s.Id = id, FindStoredSummary), s => s.Id,
            s =>
            {
                var row = WorkspaceSnapshotMapper.ToDailySummary(s, businessId, branchId);
                row.Id = s.Id;
                return row;
            },
            onInserted: (row, s) => s.Id = row.Id);
        Upsert(changes.StockCounts, c => c.Id, c => WorkspaceSnapshotMapper.ToStockCount(c, businessId, branchId));
        Upsert(changes.ProductionOrders, o => o.Id, o => WorkspaceSnapshotMapper.ToProductionOrder(o, businessId, branchId));
        Upsert(changes.StockMovements, m => m.Id, m => WorkspaceSnapshotMapper.ToStockMovement(m, businessId, branchId));

        Remove(changes.Users);
        Remove(changes.Categories);
        Remove(changes.Ingredients);
        Remove(changes.Suppliers, sharedSuppliers);
        Remove(changes.Recipes);
        Remove(changes.Products);
        Remove(changes.Invoices);
        Remove(changes.CashRegisters);
        Remove(changes.Sales);
        Remove(changes.SaleRefunds);
        Remove(changes.FiscalDocuments);
        Remove(changes.AccountPayments);
        Remove(changes.CashMovements);
        Remove(changes.CashCounts);
        Remove(changes.Summaries);
        Remove(changes.StockCounts);
        Remove(changes.StockMovements);
        Remove(changes.ProductionOrders);

        db.SaveChanges();
        AdvanceSequences();
        tx.Commit();

        foreach (var assign in _generatedIdAssignments)
        {
            assign();
        }
    }

    private void StageSettings(BusinessSettingsRow? settings)
    {
        if (settings == null)
        {
            return;
        }

        var business = db.Businesses.FirstOrDefault(b => b.Id == businessId)
            ?? throw new InvalidOperationException($"El negocio {businessId} no existe.");
        business.TaxCondition = settings.TaxCondition;
        business.OperationalSettingsJson = settings.OperationalSettingsJson;
    }

    // These rows point to a removed record but their own in-memory record may be unchanged, or lives outside the workspace.
    private void DetachReferencesToRemoved(WorkspaceChanges changes)
    {
        if (changes.Users.RemovedIds is { Count: > 0 } users)
        {
            db.UserSessions.Where(s => s.BusinessId == businessId && users.Contains(s.UserId)).ExecuteDelete();
        }

        if (changes.Invoices.RemovedIds is { Count: > 0 } invoices)
        {
            db.Invoices
                .Where(i => i.BusinessId == businessId && i.ReplacesInvoiceId != null && invoices.Contains(i.ReplacesInvoiceId.Value))
                .ExecuteUpdate(setters => setters.SetProperty(i => i.ReplacesInvoiceId, (int?)null));
        }

        if (changes.Recipes.RemovedIds is { Count: > 0 } recipes)
        {
            var ownRecipes = db.Recipes.Where(r => r.BusinessId == businessId).Select(r => r.Id);
            db.RecipeSubRecipes
                .Where(sr => recipes.Contains(sr.SubRecipeId) && ownRecipes.Contains(sr.RecipeId))
                .ExecuteDelete();
        }
    }

    // Pending changes may swap or reuse a unique name, which no statement order can satisfy. Rows about to be rewritten
    // or removed give theirs up first; the same transaction then writes the final value.
    private void ReleaseUniqueNames(WorkspaceChanges changes, HashSet<int> keptSuppliers)
    {
        if (IdsToRelease(changes.Users, u => u.Id) is { Count: > 0 } users)
        {
            OwnRows<User>(users).ExecuteUpdate(row => row.SetProperty(u => u.NormalizedUsername, u => "~" + u.Id));
        }

        if (IdsToRelease(changes.Categories, c => c.Id) is { Count: > 0 } categories)
        {
            OwnRows<ProductCategory>(categories).ExecuteUpdate(row => row.SetProperty(c => c.NormalizedName, c => "~" + c.Id));
        }

        if (IdsToRelease(changes.Suppliers, s => s.Id) is { Count: > 0 } suppliers)
        {
            suppliers.RemoveAll(keptSuppliers.Contains);
            OwnRows<Supplier>(suppliers).ExecuteUpdate(row => row.SetProperty(s => s.Cuit, s => "~" + s.Id));
        }
    }

    // A single change has nothing in the same save to collide with.
    private static List<int> IdsToRelease<T>(RecordChanges<T> changes, Func<T, int> idOf) where T : class
    {
        var ids = changes.Changed.Select(idOf).Concat(changes.RemovedIds).ToList();
        return ids.Count > 1 ? ids : [];
    }

    // Suppliers are shared by the business: a sibling branch may still have invoices from one removed here.
    private HashSet<int> SuppliersUsedByOtherBranches(List<int> removedIds) => removedIds.Count == 0
        ? []
        : db.Invoices
            .Where(i => i.BusinessId == businessId && i.BranchId != branchId && removedIds.Contains(i.SupplierId))
            .Select(i => i.SupplierId)
            .ToHashSet();

    private int FindStoredCashCount(CashCount count) => db.CashCounts
        .Where(c => c.BusinessId == businessId && c.BranchId == branchId && c.CashRegisterId == count.CashRegisterId)
        .Select(c => c.Id)
        .FirstOrDefault();

    private int FindStoredSummary(DailySummary summary) => summary.CashRegisterId == null
        ? 0
        : db.DailySummaries
            .Where(s => s.BusinessId == businessId && s.BranchId == branchId && s.CashRegisterId == summary.CashRegisterId)
            .Select(s => s.Id)
            .FirstOrDefault();

    // Counts and summaries get their Id from the database: a row already stored for the register is that same record.
    private static List<T> AssignKnownId<T>(IEnumerable<T> records, Func<T, int> idOf, Action<T, int> setId, Func<T, int> findStoredId)
    {
        var list = records.ToList();
        foreach (var record in list.Where(r => idOf(r) == 0))
        {
            setId(record, findStoredId(record));
        }

        return list;
    }

    private void Upsert<T>(RecordChanges<T> changes, Func<T, int> idOf, Func<T, T> toRow, Action<T, T>? applyToStored = null)
        where T : class => Upsert(changes.Changed.ToList(), idOf, toRow, applyToStored);

    private void Upsert<T>(List<T> records, Func<T, int> idOf, Func<T, T> toRow,
        Action<T, T>? applyToStored = null, Action<T, T>? onInserted = null) where T : class
    {
        if (records.Count == 0)
        {
            return;
        }

        var entityType = db.Model.FindEntityType(typeof(T))!;
        var ids = records.Select(idOf).Where(id => id != 0).ToList();
        var storedById = ids.Count == 0
            ? []
            : OwnedPaths(entityType).Aggregate(OwnRows<T>(ids), (query, path) => query.Include(path)).ToDictionary(idOf);

        foreach (var record in records)
        {
            var id = idOf(record);
            if (!storedById.TryGetValue(id, out var stored))
            {
                var row = toRow(record);
                db.Add(row);
                if (onInserted != null)
                {
                    _generatedIdAssignments.Add(() => onInserted(row, record));
                }
                else
                {
                    var table = entityType.GetTableName()!;
                    _insertedIds[table] = Math.Max(id, _insertedIds.GetValueOrDefault(table));
                }
            }
            else if (applyToStored != null)
            {
                applyToStored(stored, record);
            }
            else
            {
                Overwrite(db.Entry(stored), toRow(record));
            }
        }
    }

    private void Overwrite<T>(EntityEntry<T> stored, T row) where T : class
    {
        stored.CurrentValues.SetValues(row);
        foreach (var collection in WorkspaceFingerprint.OwnedCollections(stored.Metadata))
        {
            var property = collection.PropertyInfo!;
            var storedChildren = (IList?)property.GetValue(stored.Entity);
            if (storedChildren == null)
            {
                property.SetValue(stored.Entity, property.GetValue(row));
                continue;
            }

            db.RemoveRange(storedChildren.Cast<object>().ToList());
            foreach (var child in (IList?)property.GetValue(row) ?? Array.Empty<object>())
            {
                storedChildren.Add(child);
            }
        }
    }

    private void Remove<T>(RecordChanges<T> changes, HashSet<int>? keep = null) where T : class
    {
        var ids = keep == null ? changes.RemovedIds : changes.RemovedIds.Where(id => !keep.Contains(id)).ToList();
        if (ids.Count > 0)
        {
            db.RemoveRange(OwnRows<T>(ids).ToList());
        }
    }

    // Never reaches a row of another business or branch, whatever Id memory holds.
    private IQueryable<T> OwnRows<T>(List<int> ids) where T : class
    {
        var rows = db.Set<T>().Where(x => EF.Property<int>(x, nameof(ITenantScoped.BusinessId)) == businessId
            && ids.Contains(EF.Property<int>(x, "Id")));
        return typeof(IBranchScoped).IsAssignableFrom(typeof(T))
            ? rows.Where(x => EF.Property<int>(x, nameof(IBranchScoped.BranchId)) == branchId)
            : rows;
    }

    private static IEnumerable<string> OwnedPaths(IEntityType entityType) =>
        WorkspaceFingerprint.OwnedCollections(entityType).SelectMany(n =>
            OwnedPaths(n.TargetEntityType).Select(child => $"{n.Name}.{child}").Prepend(n.Name));

    // Ids are assigned by the application, but registration also inserts through the sequences.
    private void AdvanceSequences()
    {
        if (!db.Database.IsNpgsql())
        {
            return;
        }

        foreach (var (table, id) in _insertedIds)
        {
            var sequence = $"\"{table}\"";
            db.Database.ExecuteSql($"""
                SELECT setval(s.name, GREATEST({id}, COALESCE(pg_sequence_last_value(s.name), 1)))
                FROM (SELECT pg_get_serial_sequence({sequence}, 'Id')::regclass AS name) s
                """);
        }
    }
}
