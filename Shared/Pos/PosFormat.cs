using System.Globalization;

namespace GastroApp.Shared.Pos;

/// <summary>Display and input helpers shared by the POS components (es-AR display, current-culture input).</summary>
public static class PosFormat
{
    // Explicit format provider: independent of the host culture and of invariant-globalization builds.
    public static readonly NumberFormatInfo ArgentineNumbers = new()
    {
        NumberDecimalSeparator = ",",
        NumberGroupSeparator = ".",
        NumberGroupSizes = new[] { 3 },
        NumberDecimalDigits = 2
    };

    /// <summary>"$ 1.234" / "$ 1.234,50": cents are shown only when present; negatives keep the sign.</summary>
    public static string Money(decimal amount)
    {
        var text = amount % 1m == 0m ? amount.ToString("N0", ArgentineNumbers) : amount.ToString("N2", ArgentineNumbers);
        return "$ " + text;
    }

    /// <summary>"23/11/2026 14:05": es-AR date and time, independent of the host culture.</summary>
    public static string DateTimeText(DateTime date) => date.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    /// <summary>A quantity typed by the user. See <see cref="Models.TypedNumber.TryParseQuantity"/>.</summary>
    public static bool TryParseDecimal(string? input, out decimal value) => Models.TypedNumber.TryParseQuantity(input, out value);

    /// <summary>An amount of money typed by the user: "15.000" is fifteen thousand.</summary>
    public static bool TryParseMoney(string? input, out decimal value) => Models.TypedNumber.TryParseMoney(input, out value);

    /// <summary>Round-trips through <see cref="TryParseDecimal"/>.</summary>
    public static string InputText(decimal value) => value.ToString("0.############", ArgentineNumbers);

    /// <summary>"15.000" / "15.000,5": money inside an input. Round-trips through <see cref="TryParseMoney"/>.</summary>
    public static string MoneyText(decimal value) => value.ToString("#,0.############", ArgentineNumbers);

    public const string InvalidDiscountValueMessage =
        "El valor del descuento debe ser un número, por ejemplo 10 o 1.500.";

    /// <summary>"Sin descuento" always means zero; any other type needs a typed decimal (same rule as the old POS).</summary>
    public static bool TryReadDiscountValue(Models.DiscountType type, string? text, out decimal value)
    {
        value = 0m;
        return type == Models.DiscountType.None || TryParseMoney(text, out value);
    }

    /// <summary>Full label, as in the select and the receipt.</summary>
    public static string PaymentLabel(Models.PaymentMethod method) => method switch
    {
        Models.PaymentMethod.Cash => "Efectivo",
        Models.PaymentMethod.DebitCard => "Tarjeta de débito",
        Models.PaymentMethod.CreditCard => "Tarjeta de crédito",
        Models.PaymentMethod.Transfer => "Transferencia",
        Models.PaymentMethod.MercadoPago => "Mercado Pago",
        Models.PaymentMethod.Other => "Otro",
        _ => "Medio inválido"
    };

    /// <summary>Compact label for the one-click method chips.</summary>
    public static string PaymentShortLabel(Models.PaymentMethod method) => method switch
    {
        Models.PaymentMethod.DebitCard => "Débito",
        Models.PaymentMethod.CreditCard => "Crédito",
        _ => PaymentLabel(method)
    };

    public static string DecimalSeparator => ArgentineNumbers.NumberDecimalSeparator;

    /// <summary>What a customer usually hands over for an amount: the next round figures, never less than it.</summary>
    public static IReadOnlyList<decimal> LikelyCash(decimal amount) =>
        new[] { 1000m, 5000m, 10000m, 20000m }.Select(bill => Math.Ceiling(amount / bill) * bill).Where(cash => cash > amount).Distinct().Order().ToList();
}
