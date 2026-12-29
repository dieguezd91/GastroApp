using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>What the database holds for one loaded workspace, as fingerprints per record. Guarded by the workspace SyncRoot.</summary>
internal sealed class WorkspaceBaseline(int businessId, int branchId)
{
    private readonly Dictionary<Type, Dictionary<int, UInt128>> _records = new();

    public BusinessSettingsRow? Settings { get; private set; }

    public bool IsFor(int business, int branch) => business == businessId && branch == branchId;

    public static WorkspaceBaseline Capture(DataStorageService storage, WorkspaceFingerprint fingerprint, int businessId, int branchId)
    {
        var baseline = new WorkspaceBaseline(businessId, branchId);
        WorkspaceChanges.Detect(storage, baseline, fingerprint).MarkStored(baseline);
        return baseline;
    }

    public Dictionary<int, UInt128> RecordsOf<T>()
    {
        if (!_records.TryGetValue(typeof(T), out var records))
        {
            _records[typeof(T)] = records = new Dictionary<int, UInt128>();
        }

        return records;
    }

    public void MarkSettingsStored(BusinessSettingsRow settings) => Settings = settings;
}

internal sealed record BusinessSettingsRow(TaxCondition? TaxCondition, string? OperationalSettingsJson)
{
    public static BusinessSettingsRow From(BusinessSettings? settings) =>
        new(settings?.TaxCondition, BusinessSettingsService.SerializeOperationalSettings(settings?.Operational));
}

/// <summary>Records of one kind that differ from the database. Id 0 means the database still has to assign it.</summary>
internal sealed class RecordChanges<T> where T : class
{
    private readonly Func<T, int> _idOf;
    private readonly List<(T Record, UInt128 Fingerprint)> _changed = [];

    public RecordChanges(IEnumerable<T?> records, Func<T, int> idOf, WorkspaceBaseline baseline, WorkspaceFingerprint fingerprint, FingerprintBuffer buffer)
    {
        _idOf = idOf;
        var stored = baseline.RecordsOf<T>();
        var current = new HashSet<int>(stored.Count);
        foreach (var record in records)
        {
            if (record == null)
            {
                continue;
            }

            var id = idOf(record);
            current.Add(id);
            var hash = fingerprint.Compute(record, buffer);
            if (id == 0 || !stored.TryGetValue(id, out var storedHash) || storedHash != hash)
            {
                _changed.Add((record, hash));
            }
        }

        RemovedIds = stored.Keys.Where(id => !current.Contains(id)).ToList();
    }

    public IEnumerable<T> Changed => _changed.Select(c => c.Record);
    public List<int> RemovedIds { get; }
    public bool Any => _changed.Count > 0 || RemovedIds.Count > 0;

    public void MarkStored(WorkspaceBaseline baseline)
    {
        var stored = baseline.RecordsOf<T>();
        foreach (var id in RemovedIds)
        {
            stored.Remove(id);
        }

        foreach (var (record, hash) in _changed)
        {
            stored[_idOf(record)] = hash;
        }
    }
}

/// <summary>Difference between a workspace in memory and its last stored state.</summary>
internal sealed class WorkspaceChanges
{
    private WorkspaceChanges(DataStorageService storage, WorkspaceBaseline baseline, WorkspaceFingerprint fingerprint)
    {
        var buffer = new FingerprintBuffer();
        RecordChanges<T> Find<T>(IEnumerable<T?> records, Func<T, int> idOf) where T : class =>
            new(records, idOf, baseline, fingerprint, buffer);

        var settings = BusinessSettingsRow.From(storage.BusinessSettings);
        Settings = settings == baseline.Settings ? null : settings;
        Users = Find(storage.Users.Where(u => u != null && !string.IsNullOrWhiteSpace(u.Username)), u => u.Id);
        Categories = Find(storage.ProductCategories, c => c.Id);
        Ingredients = Find(storage.Ingredients, i => i.Id);
        Suppliers = Find(storage.Suppliers, s => s.Id);
        Recipes = Find(storage.Recipes, r => r.Id);
        Products = Find(storage.Products, p => p.Id);
        Invoices = Find(storage.Invoices, i => i.Id);
        CashRegisters = Find(storage.CashRegisters, r => r.Id);
        Sales = Find(storage.Sales, s => s.Id);
        SaleRefunds = Find(storage.SaleRefunds, r => r.Id);
        FiscalDocuments = Find(storage.FiscalDocuments, f => f.Id);
        AccountPayments = Find(storage.AccountPayments, p => p.Id);
        CashMovements = Find(storage.CashMovements, m => m.Id);
        CashCounts = Find(storage.CashCounts, c => c.Id);
        Summaries = Find(storage.Summaries, s => s.Id);
        StockCounts = Find(storage.StockCounts, c => c.Id);
        StockMovements = Find(storage.StockMovements, m => m.Id);
        ProductionOrders = Find(storage.ProductionOrders, o => o.Id);
    }

    public BusinessSettingsRow? Settings { get; }
    public RecordChanges<User> Users { get; }
    public RecordChanges<ProductCategory> Categories { get; }
    public RecordChanges<Ingredient> Ingredients { get; }
    public RecordChanges<Supplier> Suppliers { get; }
    public RecordChanges<Recipe> Recipes { get; }
    public RecordChanges<Product> Products { get; }
    public RecordChanges<Invoice> Invoices { get; }
    public RecordChanges<CashRegister> CashRegisters { get; }
    public RecordChanges<Sale> Sales { get; }
    public RecordChanges<SaleRefund> SaleRefunds { get; }
    public RecordChanges<FiscalDocument> FiscalDocuments { get; }
    public RecordChanges<AccountPayment> AccountPayments { get; }
    public RecordChanges<CashMovement> CashMovements { get; }
    public RecordChanges<CashCount> CashCounts { get; }
    public RecordChanges<DailySummary> Summaries { get; }
    public RecordChanges<StockCount> StockCounts { get; }
    public RecordChanges<StockMovement> StockMovements { get; }
    public RecordChanges<ProductionOrder> ProductionOrders { get; }

    public bool Any => Settings != null || Users.Any || Categories.Any || Ingredients.Any || Suppliers.Any || Recipes.Any
        || Products.Any || Invoices.Any || CashRegisters.Any || Sales.Any || SaleRefunds.Any || FiscalDocuments.Any
        || AccountPayments.Any || CashMovements.Any || CashCounts.Any || Summaries.Any || StockCounts.Any || StockMovements.Any
        || ProductionOrders.Any;

    public static WorkspaceChanges Detect(DataStorageService storage, WorkspaceBaseline baseline, WorkspaceFingerprint fingerprint) =>
        new(storage, baseline, fingerprint);

    /// <summary>Call only after the changes were committed.</summary>
    public void MarkStored(WorkspaceBaseline baseline)
    {
        if (Settings != null)
        {
            baseline.MarkSettingsStored(Settings);
        }

        Users.MarkStored(baseline);
        Categories.MarkStored(baseline);
        Ingredients.MarkStored(baseline);
        Suppliers.MarkStored(baseline);
        Recipes.MarkStored(baseline);
        Products.MarkStored(baseline);
        Invoices.MarkStored(baseline);
        CashRegisters.MarkStored(baseline);
        Sales.MarkStored(baseline);
        SaleRefunds.MarkStored(baseline);
        FiscalDocuments.MarkStored(baseline);
        AccountPayments.MarkStored(baseline);
        CashMovements.MarkStored(baseline);
        CashCounts.MarkStored(baseline);
        Summaries.MarkStored(baseline);
        StockCounts.MarkStored(baseline);
        StockMovements.MarkStored(baseline);
        ProductionOrders.MarkStored(baseline);
    }
}
