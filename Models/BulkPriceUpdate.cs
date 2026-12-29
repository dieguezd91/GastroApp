namespace GastroApp.Models;

/// <summary>Category filter scope for bulk price adjustments.</summary>
public enum BulkPriceCategoryScope
{
    All = 0,
    SpecificCategory = 1,
    Uncategorized = 2
}

/// <summary>Parameters for previewing or applying a percentage-based bulk price adjustment.</summary>
public sealed record BulkPriceUpdateRequest(
    decimal Percentage,
    BulkPriceCategoryScope CategoryScope = BulkPriceCategoryScope.All,
    int? CategoryId = null,
    bool OnlyActive = true,
    decimal RoundingStep = 0m);

/// <summary>Single product preview row for a bulk price update.</summary>
public sealed record BulkPricePreviewItem(
    int ProductId,
    string ProductName,
    string CategoryName,
    decimal CurrentPrice,
    decimal NewPrice,
    decimal? Cost,
    decimal? CurrentMargin,
    decimal? NewMargin,
    decimal? CurrentTakeawayPrice = null,
    decimal? NewTakeawayPrice = null);

/// <summary>Outcome returned after applying a bulk price update.</summary>
public sealed record BulkPriceUpdateResult(
    int UpdatedCount,
    IReadOnlyList<BulkPricePreviewItem> Items);
