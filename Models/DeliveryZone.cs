using System.Globalization;

namespace GastroApp.Models;

/// <summary>Where the business delivers and what it charges for it.</summary>
public sealed class DeliveryZone
{
    public const int MaxZones = 50;

    public string Name { get; set; } = string.Empty;
    public decimal Fee { get; set; }

    /// <summary>One zone per line: <c>Centro: 1500</c>.</summary>
    public static List<DeliveryZone> Parse(string? text) =>
        (text ?? string.Empty).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var separator = line.LastIndexOf(':');
            // A line that cannot be read is kept with an impossible fee, so saving it explains what is wrong.
            var fee = separator > 0 && TryParseFee(line[(separator + 1)..], out var value) ? value : -1m;
            return new DeliveryZone { Name = (separator > 0 ? line[..separator] : line).Trim(), Fee = fee };
        }).ToList();

    public static string Format(IEnumerable<DeliveryZone> zones) => string.Join('\n', zones.Select(z =>
        z.Fee < 0m ? z.Name : $"{z.Name}: {z.Fee.ToString("0.##", CultureInfo.InvariantCulture).Replace('.', ',')}"));

    internal static List<DeliveryZone> Clean(IEnumerable<DeliveryZone>? zones)
    {
        var clean = (zones ?? []).Select(z => new DeliveryZone { Name = z.Name?.Trim() ?? string.Empty, Fee = z.Fee }).ToList();
        if (clean.Count > MaxZones) throw new InvalidOperationException($"Se pueden cargar hasta {MaxZones} zonas de envío.");
        if (clean.FirstOrDefault(z => z.Name.Length is 0 or > Order.MaxReferenceLength || z.Fee is < 0m or > 10_000_000m) is { } wrong)
            throw new InvalidOperationException($"La zona de envío «{wrong.Name}» necesita un nombre y un costo sin separador de miles, por ejemplo «Centro: 1500».");
        if (clean.GroupBy(z => z.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } repeated)
            throw new InvalidOperationException($"La zona de envío «{repeated.Key}» está repetida.");
        return clean;
    }

    // "1.500" could be one and a half or one thousand five hundred, so only a comma separates decimals.
    private static bool TryParseFee(string text, out decimal fee) =>
        decimal.TryParse(text.Replace("$", string.Empty).Trim().Replace('.', ' ').Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out fee);
}
