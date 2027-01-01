using System.Globalization;
using System.Text.RegularExpressions;

namespace GastroApp.Models;

/// <summary>Numbers as people write them in Argentina, whatever the host culture.</summary>
public static partial class TypedNumber
{
    private const NumberStyles Styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint
        | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;

    /// <summary>
    /// A quantity: a comma or a dot is the decimal separator. "1.500" is rejected, because somebody weighing may mean one
    /// and a half and somebody counting fifteen hundred.
    /// </summary>
    public static bool TryParseQuantity(string? input, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var text = input.Trim();
        if (text.Contains('.') && text.Contains(',') || Thousands().IsMatch(text)) return false;
        return decimal.TryParse(text.Replace(',', '.'), Styles, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>An amount of money: "15.000" is fifteen thousand and "15.000,50" has cents. "$" is ignored.</summary>
    public static bool TryParseMoney(string? input, out decimal value)
    {
        var text = input?.Replace("$", string.Empty).Trim();
        return TryParseQuantity(text is not null && Thousands().IsMatch(text) ? text.Replace(".", string.Empty) : text, out value);
    }

    [GeneratedRegex(@"^[-+]?[1-9]\d{0,2}(\.\d{3})+(,\d*)?$")]
    private static partial Regex Thousands();
}
