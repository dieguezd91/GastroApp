using System.Text.Json;
using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

// Owner of the active business's fiscal and operational settings (M01+M21).
public class BusinessSettingsService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly ITenantStorageAccessor? _storageAccessor;
    private readonly RecipeService _recipeService;
    private DataStorageService _storage => _getStorage();

    public BusinessSettingsService(DataStorageService storage, RecipeService recipeService)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
        _recipeService = recipeService;
    }

    [ActivatorUtilitiesConstructor]
    public BusinessSettingsService(ITenantStorageAccessor storageAccessor, RecipeService recipeService)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        _storageAccessor = storageAccessor;
        _getStorage = storageAccessor.GetCurrent;
        _recipeService = recipeService;
    }

    // Null until an admin configures it; invoices cannot be registered meanwhile.
    public TaxCondition? TaxCondition => _storage.BusinessSettings.TaxCondition;

    public BusinessOperationalSettings OperationalSettings
    {
        get
        {
            var op = _storage.BusinessSettings.Operational ?? new BusinessOperationalSettings();
            if (op.EnabledPaymentMethods == null || op.EnabledPaymentMethods.Count == 0)
            {
                op.EnabledPaymentMethods = Enum.GetValues<PaymentMethod>().ToList();
            }
            return op.Clone();
        }
    }

    // The condition changes the cost of factura A purchases (S6), so stored recipe costs are recalculated and saved.
    public void SetTaxCondition(TaxCondition condition, User? actor)
    {
        _storageAccessor?.RequireModuleAccess();
        using var workspace = _storage.EnterScope();
        _storage.RequireLiveAdmin(actor);
        if (!Enum.IsDefined(condition))
            throw new InvalidOperationException("Elegí una condición frente al IVA válida.");

        _storage.BusinessSettings.TaxCondition = condition;
        _recipeService.RecalculateAllCosts();
    }

    public void UpdateOperationalSettings(BusinessOperationalSettings settings, User? actor)
    {
        _storageAccessor?.RequireModuleAccess();
        using var workspace = _storage.EnterScope();
        _storage.RequireLivePermission(actor, Permission.ManageFiscalSettings);
        ArgumentNullException.ThrowIfNull(settings);

        var copy = settings.Clone();
        copy.CommercialName = copy.CommercialName.Trim();
        copy.Address = copy.Address.Trim();
        copy.Phone = copy.Phone.Trim();

        if (!copy.EnableCounter && !copy.EnableSalon && !copy.EnablePickupDelivery && !copy.EnableProduction)
            throw new InvalidOperationException("Activá al menos una modalidad operativa para tu negocio.");

        copy.EnabledPaymentMethods = copy.EnabledPaymentMethods
            .Where(m => Enum.IsDefined(m))
            .Distinct()
            .ToList();
        if (copy.EnabledPaymentMethods.Count == 0)
            throw new InvalidOperationException("Habilitá al menos un medio de pago.");

        if (copy.DefaultOpeningCash < 0m)
            throw new InvalidOperationException("El fondo de caja sugerido no puede ser negativo.");
        copy.CashPoints = copy.CashPoints.Select(p => p?.Trim() ?? string.Empty).Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (copy.CashPoints.Count is 0 or > BusinessOperationalSettings.MaxCashPoints)
            throw new InvalidOperationException($"Indicá entre 1 y {BusinessOperationalSettings.MaxCashPoints} puntos de cobro.");
        if (copy.CashPoints.Any(p => p.Length > BusinessOperationalSettings.MaxCashPointNameLength))
            throw new InvalidOperationException($"El nombre de un punto de cobro no puede superar los {BusinessOperationalSettings.MaxCashPointNameLength} caracteres.");
        var orphan = _storage.CashRegisters.FirstOrDefault(r => r.IsOpen
            && !copy.CashPoints.Any(p => BusinessOperationalSettings.SameCashPoint(p, r.PointName)));
        if (orphan != null)
            throw new InvalidOperationException($"Cerrá la caja de «{orphan.PointName}» antes de quitar o renombrar ese punto de cobro.");

        copy.PreparationAreas = copy.PreparationAreas.Select(a => a?.Trim() ?? string.Empty).Where(a => a.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (copy.PreparationAreas.Count is 0 or > BusinessOperationalSettings.MaxPreparationAreas)
            throw new InvalidOperationException($"Indicá entre 1 y {BusinessOperationalSettings.MaxPreparationAreas} áreas de preparación.");
        if (copy.PreparationAreas.Any(a => a.Length > BusinessOperationalSettings.MaxPreparationAreaNameLength))
            throw new InvalidOperationException($"El nombre de un área de preparación no puede superar los {BusinessOperationalSettings.MaxPreparationAreaNameLength} caracteres.");
        var unassigned = _storage.ProductCategories.FirstOrDefault(c => c.PreparationArea != null
            && !copy.PreparationAreas.Contains(c.PreparationArea, StringComparer.OrdinalIgnoreCase));
        if (unassigned != null)
            throw new InvalidOperationException($"La categoría «{unassigned.Name}» se prepara en «{unassigned.PreparationArea}». Cambiala antes de quitar o renombrar esa área.");

        copy.DiningSectors = DiningSector.Clean(copy.DiningSectors);
        copy.DeliveryZones = DeliveryZone.Clean(copy.DeliveryZones);
        copy.Couriers = copy.Couriers.Select(c => c?.Trim() ?? string.Empty).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (copy.Couriers.Count > BusinessOperationalSettings.MaxCouriers || copy.Couriers.Any(c => c.Length > Order.MaxReferenceLength))
            throw new InvalidOperationException($"Se pueden cargar hasta {BusinessOperationalSettings.MaxCouriers} repartidores, con nombres de hasta {Order.MaxReferenceLength} caracteres.");

        if (copy.BusinessDayStartHour is < 0 or > BusinessOperationalSettings.MaxBusinessDayStartHour)
            throw new InvalidOperationException("La hora de inicio de la jornada debe estar entre las 0 y las 12.");
        if (copy.LateOrderMinutes is < 1 or > BusinessOperationalSettings.MaxLateOrderMinutes)
            throw new InvalidOperationException($"Los minutos para considerar demorado un pedido deben estar entre 1 y {BusinessOperationalSettings.MaxLateOrderMinutes}.");
        if (copy.MaxCashierDiscountPercent < 0m || copy.MaxCashierDiscountPercent > 100m)
            throw new InvalidOperationException("El tope de descuento sin supervisor debe estar entre 0% y 100%.");

        foreach (var fee in copy.PaymentMethodFees)
        {
            if (!Enum.IsDefined(fee.PaymentMethod))
                throw new InvalidOperationException("El medio de pago de la comisión no es válido.");
            if (fee.PercentageFee < 0m || fee.PercentageFee > 100m || fee.FixedFee < 0m)
                throw new InvalidOperationException("Las comisiones por medio de pago deben ser mayores o iguales a cero (y el porcentaje hasta 100%).");
        }
        copy.PaymentMethodFees = copy.PaymentMethodFees
            .GroupBy(f => f.PaymentMethod)
            .Select(g => g.Last())
            .ToList();

        foreach (var ch in copy.ChannelFees)
        {
            if (!Enum.IsDefined(ch.Channel))
                throw new InvalidOperationException("El canal de venta de la comisión no es válido.");
            if (ch.PercentageFee < 0m || ch.PercentageFee > 100m || ch.FixedFee < 0m)
                throw new InvalidOperationException("Las comisiones por canal deben ser mayores o iguales a cero (y el porcentaje hasta 100%).");
            ch.Label = string.IsNullOrWhiteSpace(ch.Label) ? ChannelLabel(ch.Channel) : ch.Label.Trim();
        }
        copy.ChannelFees = copy.ChannelFees
            .GroupBy(c => c.Channel)
            .Select(g => g.Last())
            .ToList();

        if (!Enum.IsDefined(copy.PaperWidth))
            throw new InvalidOperationException("El ancho de impresión seleccionado no es válido.");
        if (!Enum.IsDefined(copy.ArcaEnvironment))
            throw new InvalidOperationException("El entorno ARCA seleccionado no es válido.");

        copy.ReceiptFooterNote = copy.ReceiptFooterNote.Trim();
        if (copy.ReceiptFooterNote.Length > 240)
            throw new InvalidOperationException("La nota al pie del ticket no puede superar los 240 caracteres.");

        if (copy.ArcaPointOfSale < 1 || copy.ArcaPointOfSale > 99999)
            throw new InvalidOperationException("El punto de venta ARCA debe estar entre 1 y 99999.");

        if (string.IsNullOrWhiteSpace(copy.ArcaEmitterCuit))
        {
            copy.ArcaEmitterCuit = string.Empty;
        }
        else if (FiscalRules.TryNormalizeCuit(copy.ArcaEmitterCuit, out var normalizedCuit))
        {
            copy.ArcaEmitterCuit = normalizedCuit;
        }
        else
        {
            throw new InvalidOperationException("El CUIT emisor para ARCA no es válido.");
        }

        _storage.BusinessSettings.Operational = copy;
        _storage.SaveToFile();
    }

    public decimal CalculatePaymentFee(PaymentMethod method, decimal amount)
    {
        if (amount <= 0m) return 0m;
        var rule = _storage.BusinessSettings.Operational?.PaymentMethodFees
            ?.FirstOrDefault(f => f.PaymentMethod == method);
        if (rule == null) return 0m;
        return Math.Round(amount * rule.PercentageFee / 100m + rule.FixedFee, 2, MidpointRounding.AwayFromZero);
    }

    public decimal CalculateChannelFee(SalesChannel channel, decimal amount)
    {
        if (amount <= 0m) return 0m;
        var rule = _storage.BusinessSettings.Operational?.ChannelFees
            ?.FirstOrDefault(c => c.Channel == channel);
        if (rule == null) return 0m;
        return Math.Round(amount * rule.PercentageFee / 100m + rule.FixedFee, 2, MidpointRounding.AwayFromZero);
    }

    public BusinessSetupChecklist GetSetupChecklist()
    {
        using var workspace = _storage.EnterScope();
        var op = _storage.BusinessSettings.Operational ?? new BusinessOperationalSettings();
        var hasProfile = !string.IsNullOrWhiteSpace(op.CommercialName);
        var hasTax = _storage.BusinessSettings.TaxCondition.HasValue;
        var hasIngredients = _storage.Ingredients.Any(i => i != null && i.IsActive);
        var hasSuppliers = _storage.Suppliers.Any(s => s != null && s.HasFiscalData);
        var hasProducts = _storage.Products.Any(p => p != null && p.IsActive);
        var hasRecipes = _storage.Recipes.Any(r => r != null);

        List<SetupChecklistItem> items =
        [
            new("business_profile", "Completar datos comerciales y modalidades del local", hasProfile, "/settings/business", "Configurar negocio"),
            new("tax_condition", "Definir la condición frente al IVA del negocio", hasTax, "/settings/fiscal", "Datos fiscales"),
            new("ingredients", "Cargar ingredientes o importarlos desde planilla", hasIngredients, "/ingredients", "Ingredientes"),
            new("suppliers", "Registrar al menos un proveedor con CUIT", hasSuppliers, "/suppliers", "Proveedores"),
            new("products", "Cargar productos activos en el catálogo", hasProducts, "/products", "Productos"),
            new("recipes", "Estandarizar al menos una receta para costeo y stock", hasRecipes, "/recipes", "Recetas")
        ];

        return new BusinessSetupChecklist(items, items.Count(i => i.Completed), items.Count);
    }

    public static string ChannelLabel(SalesChannel channel) => channel switch
    {
        SalesChannel.Counter => "Mostrador",
        SalesChannel.Salon => "Salón / Mesas",
        SalesChannel.Pickup => "Retiro en local",
        SalesChannel.Delivery => "Delivery propio",
        SalesChannel.DeliveryApp => "Apps de delivery",
        _ => channel.ToString()
    };

    internal static string SerializeOperationalSettings(BusinessOperationalSettings? settings)
        => JsonSerializer.Serialize(settings ?? new BusinessOperationalSettings());

    internal static BusinessOperationalSettings DeserializeOperationalSettings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new BusinessOperationalSettings();
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<BusinessOperationalSettings>(json) ?? new BusinessOperationalSettings();
            if (loaded.EnabledPaymentMethods == null || loaded.EnabledPaymentMethods.Count == 0)
            {
                loaded.EnabledPaymentMethods = Enum.GetValues<PaymentMethod>().ToList();
            }
            loaded.PaymentMethodFees ??= new();
            loaded.ChannelFees ??= new();
            loaded.DiningSectors ??= new();
            loaded.DeliveryZones ??= new();
            loaded.Couriers ??= new();
            if (loaded.PreparationAreas is not { Count: > 0 })
                loaded.PreparationAreas = new BusinessOperationalSettings().PreparationAreas;
            if (!Enum.IsDefined(loaded.PaperWidth))
                loaded.PaperWidth = PrinterPaperWidth.Thermal80mm;
            if (!Enum.IsDefined(loaded.ArcaEnvironment))
                loaded.ArcaEnvironment = ArcaEnvironment.Homologation;
            if (loaded.ArcaPointOfSale <= 0)
                loaded.ArcaPointOfSale = 1;
            loaded.ReceiptFooterNote ??= string.Empty;
            loaded.ArcaEmitterCuit ??= string.Empty;
            return loaded;
        }
        catch (JsonException)
        {
            return new BusinessOperationalSettings();
        }
    }
}
