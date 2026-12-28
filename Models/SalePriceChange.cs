using GastroApp.Shared.Pos;

namespace GastroApp.Models;

/// <summary>A cart line whose price no longer matches the catalog. Without a new price, its options are not available anymore.</summary>
public sealed record SalePriceChange(string ProductName, decimal OldPrice, decimal? NewPrice, string? NewOptionsSummary)
{
    public string Message => NewPrice is { } price
        ? $"{ProductName} pasó de {PosFormat.Money(OldPrice)} a {PosFormat.Money(price)}."
        : $"Las opciones de {ProductName} cambiaron: quitalo del carrito y volvé a agregarlo.";
}

/// <summary>The sale was rejected, with nothing stored, because the catalog changed after the cart was built.</summary>
public sealed class SalePriceChangedException(SalePriceChange change) : InvalidOperationException(change.Message);
