using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

public class InvoiceService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private IngredientService? _ingredientService;
    private RecipeService? _recipeService;
    private DataStorageService _storage => _getStorage();

    public InvoiceService(DataStorageService storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
    }

    [ActivatorUtilitiesConstructor]
    public InvoiceService(
        ITenantStorageAccessor storageAccessor,
        IngredientService ingredientService,
        RecipeService recipeService)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
        _ingredientService = ingredientService;
        _recipeService = recipeService;
    }

    // Setters para evitar dependencia circular
    public void SetIngredientService(IngredientService ingredientService)
    {
        _ingredientService = ingredientService;
    }

    public void SetRecipeService(RecipeService recipeService)
    {
        _recipeService = recipeService;
    }

    public List<Invoice> GetAll()
    {
        using var workspace = _storage.EnterScope();
        return _storage.Invoices.OrderByDescending(i => i.Date).ToList();
    }

    public Invoice? GetById(int id)
    {
        using var workspace = _storage.EnterScope();
        return _storage.Invoices.FirstOrDefault(i => i.Id == id);
    }

    // The invoice is the reception (S7): each applicable item becomes an InvoiceReceipt movement linked to it.
    // Everything is validated before the invoice is stored, so a rejected invoice leaves no trace.
    public void Add(Invoice invoice, User? actor = null)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        lock (_storage.SyncRoot)
            AddCore(invoice, actor);
    }

    private void AddCore(Invoice invoice, User? actor)
    {
        var operatorUser = _storage.FindLiveUser(actor);
        if (actor != null && operatorUser == null)
            throw new UnauthorizedAccessException("Se requiere un usuario vigente para registrar la factura.");
        if (operatorUser != null && !RolePermissions.HasPermission(operatorUser.Role, Permission.ManagePurchasing))
            throw new UnauthorizedAccessException("Se requiere un usuario administrador vigente.");

        ValidateFiscalData(invoice);
        var batch = PrepareReceipts(invoice, operatorUser);

        foreach (var tax in invoice.OtherTaxes)
            tax.Detail = (tax.Detail ?? string.Empty).Trim();
        invoice.Status = InvoiceStatus.Active;
        invoice.Id = _storage.GetNextInvoiceId();
        foreach (var item in invoice.Items)
        {
            item.InvoiceId = invoice.Id;
        }
        _storage.Invoices.Add(invoice);

        if (batch != null)
        {
            foreach (var movement in batch.Movements)
                movement.InvoiceId = invoice.Id;
            _ingredientService!.Commit(batch);
        }

        PersistAndRecalculateRecipes();
    }

    // P11: cancels an active invoice, records linked InvoiceReversal stock movements (even if stock becomes negative),
    // excludes it from ingredient costing, and recalculates affected recipe costs.
    public Invoice Cancel(int invoiceId, string? reason, User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        lock (_storage.SyncRoot)
            return CancelCore(invoiceId, reason, actor);
    }

    private Invoice CancelCore(int invoiceId, string? reason, User? actor)
    {
        var user = _storage.RequireLivePermission(actor, Permission.ManagePurchasing);
        var invoice = GetById(invoiceId)
            ?? throw new InvalidOperationException("La factura no existe.");
        if (invoice.Status == InvoiceStatus.Cancelled)
            throw new InvalidOperationException("La factura ya está anulada.");

        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
            throw new InvalidOperationException("Debe indicar el motivo de la anulación de la factura.");

        var now = BusinessClock.Now;
        var requests = BuildReversalRequests(invoice, trimmedReason);
        var batch = _ingredientService != null && requests.Count > 0
            ? _ingredientService.Prepare(requests, user, now)
            : null;

        invoice.Status = InvoiceStatus.Cancelled;
        invoice.CancelledAt = now;
        invoice.CancelledByUserId = user.Id;
        invoice.CancelledByUsername = user.Username;
        invoice.CancellationReason = trimmedReason;

        if (batch != null)
        {
            _ingredientService!.Commit(batch);
        }

        PersistAndRecalculateRecipes();
        return invoice;
    }

    // P11: atomically cancels the original invoice and creates a validated replacement invoice linked via ReplacesInvoiceId,
    // reconciling stock (InvoiceReversal + InvoiceReceipt) and recipe costs together.
    public Invoice Correct(int originalInvoiceId, Invoice replacement, string? reason, User? actor)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        lock (_storage.SyncRoot)
            return CorrectCore(originalInvoiceId, replacement, reason, actor);
    }

    private Invoice CorrectCore(int originalInvoiceId, Invoice replacement, string? reason, User? actor)
    {
        var user = _storage.RequireLivePermission(actor, Permission.ManagePurchasing);
        var original = GetById(originalInvoiceId)
            ?? throw new InvalidOperationException("La factura no existe.");
        if (original.Status == InvoiceStatus.Cancelled)
            throw new InvalidOperationException("No se puede corregir una factura que ya está anulada.");

        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
            throw new InvalidOperationException("Debe indicar el motivo de la corrección de la factura.");

        ValidateFiscalData(replacement);

        var now = BusinessClock.Now;
        var reversalRequests = BuildReversalRequests(original, trimmedReason);
        var receiptRequests = BuildReceiptRequests(replacement);

        StockMovementBatch? batch = null;
        if (_ingredientService != null && (reversalRequests.Count > 0 || receiptRequests.Count > 0))
        {
            var combined = new List<StockMovementRequest>(reversalRequests.Count + receiptRequests.Count);
            combined.AddRange(reversalRequests);
            combined.AddRange(receiptRequests);
            batch = _ingredientService.Prepare(combined, user, now);
        }

        foreach (var tax in replacement.OtherTaxes)
            tax.Detail = (tax.Detail ?? string.Empty).Trim();

        replacement.Id = _storage.GetNextInvoiceId();
        replacement.Status = InvoiceStatus.Active;
        replacement.ReplacesInvoiceId = original.Id;
        foreach (var item in replacement.Items)
        {
            item.InvoiceId = replacement.Id;
        }

        original.Status = InvoiceStatus.Cancelled;
        original.CancelledAt = now;
        original.CancelledByUserId = user.Id;
        original.CancelledByUsername = user.Username;
        original.CancellationReason = trimmedReason;

        _storage.Invoices.Add(replacement);

        if (batch != null)
        {
            foreach (var movement in batch.Movements.Where(m => m.Type == StockMovementType.InvoiceReceipt))
            {
                movement.InvoiceId = replacement.Id;
            }
            _ingredientService!.Commit(batch);
        }

        PersistAndRecalculateRecipes();
        return replacement;
    }

    private void PersistAndRecalculateRecipes()
    {
        if (_recipeService != null)
        {
            _recipeService.RecalculateAllCosts();
        }
        else
        {
            _storage.SaveToFile();
        }
    }

    // Business condition, supplier, derived type, legend, VAT and other taxes (S1-S5). Changes nothing.
    private void ValidateFiscalData(Invoice invoice)
    {
        var businessCondition = _storage.BusinessSettings.TaxCondition;
        if (!businessCondition.HasValue)
            throw new InvalidOperationException("Configurá la condición frente al IVA del negocio en Datos fiscales antes de registrar facturas.");

        var supplier = _storage.Suppliers.FirstOrDefault(s => s.Id == invoice.SupplierId);
        if (supplier == null)
            throw new InvalidOperationException("Seleccioná un proveedor.");
        if (!supplier.HasFiscalData)
            throw new InvalidOperationException("Completá el CUIT y la condición frente al IVA del proveedor antes de registrar la factura.");

        var supplierCondition = supplier.TaxCondition!.Value;
        var expected = FiscalRules.ExpectedInvoiceType(supplierCondition, businessCondition.Value);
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
            throw new InvalidOperationException($"Las facturas {expected} no discriminan IVA por ítem.");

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

    private List<StockMovementRequest> BuildReceiptRequests(Invoice invoice)
    {
        var requests = new List<StockMovementRequest>();
        foreach (var item in invoice.Items)
        {
            var ingredient = _storage.Ingredients.FirstOrDefault(i => i.Id == item.IngredientId);
            if (ingredient == null) continue;

            decimal? quantityInBaseUnit;
            try { quantityInBaseUnit = UnitConverter.Convert(item.Quantity, item.Unit, ingredient.Unit); }
            catch (OverflowException) { throw new InvalidOperationException("La cantidad de la factura supera el límite permitido."); }
            if (quantityInBaseUnit == null) continue;
            if (quantityInBaseUnit.Value <= 0m)
                throw new InvalidOperationException("La cantidad de cada ítem de la factura debe ser positiva.");

            requests.Add(new StockMovementRequest
            {
                IngredientId = ingredient.Id,
                Type = StockMovementType.InvoiceReceipt,
                Quantity = quantityInBaseUnit.Value
            });
        }

        return requests;
    }

    private List<StockMovementRequest> BuildReversalRequests(Invoice invoice, string reason)
    {
        var requests = new List<StockMovementRequest>();
        foreach (var item in invoice.Items)
        {
            var ingredient = _storage.Ingredients.FirstOrDefault(i => i.Id == item.IngredientId);
            if (ingredient == null) continue;

            decimal? quantityInBaseUnit;
            try { quantityInBaseUnit = UnitConverter.Convert(item.Quantity, item.Unit, ingredient.Unit); }
            catch (OverflowException) { throw new InvalidOperationException("La cantidad de la factura supera el límite permitido."); }
            if (quantityInBaseUnit == null || quantityInBaseUnit.Value <= 0m) continue;

            requests.Add(new StockMovementRequest
            {
                IngredientId = ingredient.Id,
                Type = StockMovementType.InvoiceReversal,
                Quantity = -quantityInBaseUnit.Value,
                Reason = reason,
                InvoiceId = invoice.Id
            });
        }

        return requests;
    }

    private StockMovementBatch? PrepareReceipts(Invoice invoice, User? operatorUser)
    {
        if (_ingredientService == null) return null;
        var requests = BuildReceiptRequests(invoice);
        return requests.Count == 0 ? null : _ingredientService.Prepare(requests, operatorUser, BusinessClock.Now);
    }

    public void Update(Invoice invoice)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        lock (_storage.SyncRoot)
            UpdateCore(invoice);
    }

    private void UpdateCore(Invoice invoice)
    {
        var existing = GetById(invoice.Id);
        if (existing != null)
        {
            existing.Date = invoice.Date;
            existing.SupplierId = invoice.SupplierId;
            existing.InvoiceNumber = invoice.InvoiceNumber;
            existing.Notes = invoice.Notes;
            existing.Items = invoice.Items;
            existing.Type = invoice.Type;
            existing.Legend = invoice.Legend;
            existing.ContainedVat = invoice.ContainedVat;
            existing.OtherTaxes = invoice.OtherTaxes;
            _storage.SaveToFile();
        }
    }

    public void Delete(int id)
    {
        _storageAccessor?.RequireModuleAccess(AppModule.RecipesAndCosts);
        lock (_storage.SyncRoot)
            DeleteCore(id);
    }

    private void DeleteCore(int id)
    {
        var invoice = GetById(id);
        if (invoice != null)
        {
            _storage.Invoices.Remove(invoice);
            _storage.SaveToFile();
        }
    }

    // Obtener último costo para un ingrediente (más reciente, solo facturas activas).
    public decimal? GetLastPriceForIngredient(int ingredientId)
    {
        using var workspace = _storage.EnterScope();
        return GetLastPriceForIngredient(_storage, ingredientId);
    }

    internal static decimal? GetLastPriceForIngredient(DataStorageService storage, int ingredientId)
    {
        var business = storage.BusinessSettings.TaxCondition;
        var last = storage.Invoices
            .Where(inv => inv.Status == InvoiceStatus.Active)
            .OrderByDescending(inv => inv.Date)
            .ThenByDescending(inv => inv.Id)
            .SelectMany(inv => inv.Items.Select(item => (Invoice: inv, Item: item)))
            .FirstOrDefault(entry => entry.Item.IngredientId == ingredientId);

        return last.Item == null ? null : FiscalRules.UnitCost(last.Invoice, last.Item, business);
    }

    // Historial de costos para un ingrediente (más reciente primero, solo facturas activas).
    public List<(DateTime Date, decimal Price)> GetPriceHistory(int ingredientId)
    {
        using var workspace = _storage.EnterScope();
        var business = _storage.BusinessSettings.TaxCondition;
        return _storage.Invoices
            .Where(inv => inv.Status == InvoiceStatus.Active)
            .OrderByDescending(inv => inv.Date)
            .ThenByDescending(inv => inv.Id)
            .SelectMany(inv => inv.Items.Where(item => item.IngredientId == ingredientId)
                .Select(item => (inv.Date, FiscalRules.UnitCost(inv, item, business))))
            .ToList();
    }
}
