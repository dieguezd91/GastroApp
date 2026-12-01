namespace GastroApp.Models;

/// <summary>Single historical purchase line with VAT-adjusted unit cost for a supplier and ingredient.</summary>
public sealed record SupplierPriceEntry(
    int InvoiceId,
    DateTime Date,
    string InvoiceNumber,
    int SupplierId,
    string SupplierName,
    int IngredientId,
    string IngredientName,
    string Unit,
    decimal Quantity,
    decimal UnitCost,
    decimal? PreviousSupplierUnitCost,
    decimal? ChangePercent,
    InvoiceType? InvoiceType);

/// <summary>Latest and historical pricing summary per (Ingredient, Supplier) pair for price comparison.</summary>
public sealed record SupplierIngredientPriceSummary(
    int IngredientId,
    string IngredientName,
    string Unit,
    int SupplierId,
    string SupplierName,
    decimal LatestUnitCost,
    DateTime LatestDate,
    decimal? PreviousUnitCost,
    decimal? ChangePercent,
    decimal MinUnitCost,
    decimal MaxUnitCost,
    int InvoiceCount,
    bool IsBestPrice);

/// <summary>Active product whose effective margin against its recipe cost fell below target.</summary>
public sealed record MarginErosionProduct(
    int ProductId,
    string ProductName,
    decimal SalePrice,
    decimal RecipeUnitCost,
    decimal MarginPercent,
    int RecipeId,
    string RecipeName);

/// <summary>Alert triggered when an ingredient's latest active invoice cost increases beyond threshold.</summary>
public sealed record PriceIncreaseAlert(
    int IngredientId,
    string IngredientName,
    string Unit,
    int LatestInvoiceId,
    DateTime LatestDate,
    int SupplierId,
    string SupplierName,
    decimal PreviousCost,
    decimal CurrentCost,
    decimal IncreasePercent,
    IReadOnlyList<string> AffectedRecipeNames,
    IReadOnlyList<MarginErosionProduct> LowMarginProducts);

/// <summary>Suggested replenishment line for an active ingredient below minimum or projected consumption.</summary>
public sealed record SuggestedPurchaseItem(
    int IngredientId,
    string IngredientName,
    string Unit,
    decimal CurrentStock,
    decimal MinStock,
    decimal RecentConsumption,
    decimal AverageDailyConsumption,
    decimal ProjectedNeed,
    decimal TargetStock,
    decimal SuggestedQuantity,
    int? UsualSupplierId,
    string UsualSupplierName,
    decimal? EstimatedUnitCost,
    decimal? EstimatedSubtotal,
    string Reason);

/// <summary>Suggested purchase items grouped by usual supplier (or "Sin proveedor habitual").</summary>
public sealed record SuggestedPurchaseSupplierGroup(
    int? SupplierId,
    string SupplierName,
    IReadOnlyList<SuggestedPurchaseItem> Items,
    decimal EstimatedTotal,
    bool HasUnknownPrices);

/// <summary>Full suggested purchase order plan computed from stock minimums and recent consumption.</summary>
public sealed record SuggestedPurchaseOrder(
    DateTime AsOfDate,
    int ConsumptionDays,
    int TargetCoverageDays,
    IReadOnlyList<SuggestedPurchaseSupplierGroup> Groups,
    int TotalItemCount,
    decimal TotalEstimatedAmount);
