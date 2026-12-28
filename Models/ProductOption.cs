using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GastroApp.Shared.Pos;

namespace GastroApp.Models;

/// <summary>Configurable variant or add-on group attached to a catalog product (M02/M03).</summary>
public class ProductOptionGroup
{
    [JsonIgnore]
    public int Id { get; set; }

    public int ProductId { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsRequired { get; set; }
    public bool AllowMultiple { get; set; }
    public int MaxSelections { get; set; } = 1;
    public int SortOrder { get; set; }
    public List<ProductOptionItem> Options { get; set; } = new();

    [JsonIgnore]
    public Product? Product { get; set; }
}

/// <summary>Individual selectable option inside a <see cref="ProductOptionGroup"/>.</summary>
public class ProductOptionItem
{
    [JsonIgnore]
    public int Id { get; set; }

    public int OptionGroupId { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal PriceDelta { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }

    [JsonIgnore]
    public ProductOptionGroup? OptionGroup { get; set; }
}

/// <summary>Validation and pricing rules for product variants and add-ons (M02/M03).</summary>
public static class ProductOptionRules
{
    public static void ValidateOptionGroups(decimal basePrice, IEnumerable<ProductOptionGroup>? groups)
    {
        if (groups == null) return;

        var seenGroupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            if (group == null)
                throw new InvalidOperationException("El grupo de opciones es inválido.");

            var groupName = (group.Name ?? string.Empty).Trim();
            if (groupName.Length == 0)
                throw new InvalidOperationException("Ingresá un nombre para cada grupo de opciones.");
            if (!seenGroupNames.Add(groupName))
                throw new InvalidOperationException($"No se puede repetir el grupo de opciones «{groupName}».");

            var options = group.Options ?? new List<ProductOptionItem>();
            if (options.Count == 0)
                throw new InvalidOperationException($"El grupo «{groupName}» debe tener al menos una opción.");

            if (!group.AllowMultiple)
            {
                group.MaxSelections = 1;
            }
            else if (group.MaxSelections < 0)
            {
                throw new InvalidOperationException($"El máximo de selecciones en «{groupName}» no puede ser negativo.");
            }

            var seenOptionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var opt in options)
            {
                if (opt == null)
                    throw new InvalidOperationException("La opción del producto es inválida.");
                var optName = (opt.Name ?? string.Empty).Trim();
                if (optName.Length == 0)
                    throw new InvalidOperationException($"Ingresá un nombre para cada opción de «{groupName}».");
                if (!seenOptionNames.Add(optName))
                    throw new InvalidOperationException($"No se puede repetir la opción «{optName}» en «{groupName}».");
                // The summary of the cart line lists several chosen options separated by commas.
                if (group.AllowMultiple && optName.Contains(','))
                    throw new InvalidOperationException($"La opción «{optName}» no puede llevar coma porque en «{groupName}» se pueden elegir varias.");
                if (basePrice + opt.PriceDelta < 0m)
                    throw new InvalidOperationException($"El recargo o descuento de «{optName}» deja el precio por debajo de cero.");
            }
        }
    }

    public static (decimal UnitPrice, string Summary) ValidateAndPriceSelection(
        Product product,
        IReadOnlyList<(ProductOptionGroup Group, IReadOnlyList<ProductOptionItem> Items)> selections)
    {
        ArgumentNullException.ThrowIfNull(product);

        var byGroup = new Dictionary<ProductOptionGroup, IReadOnlyList<ProductOptionItem>>();
        foreach (var (g, items) in selections)
        {
            byGroup[g] = items;
        }

        decimal totalDelta = 0m;
        var summaryParts = new List<string>();

        foreach (var group in (product.OptionGroups ?? []).OrderBy(g => g.SortOrder).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var activeOptions = (group.Options ?? []).Where(o => o.IsActive).ToList();
            if (activeOptions.Count == 0) continue;

            var chosen = byGroup.TryGetValue(group, out var selected)
                ? selected.Where(i => i != null && i.IsActive).Distinct().ToList()
                : new List<ProductOptionItem>();

            if (group.IsRequired && chosen.Count == 0)
                throw new InvalidOperationException($"Elegí al menos una opción en «{group.Name}».");

            if (!group.AllowMultiple && chosen.Count > 1)
                throw new InvalidOperationException($"Solo podés elegir una opción en «{group.Name}».");

            if (group.AllowMultiple && group.MaxSelections > 0 && chosen.Count > group.MaxSelections)
                throw new InvalidOperationException($"Podés elegir hasta {group.MaxSelections} opciones en «{group.Name}».");

            if (chosen.Count == 0) continue;

            foreach (var item in chosen)
            {
                totalDelta += item.PriceDelta;
            }

            var itemText = string.Join(", ", chosen.Select(i =>
                i.PriceDelta == 0m
                    ? i.Name
                    : i.PriceDelta > 0m
                        ? $"{i.Name} (+{PosFormat.Money(i.PriceDelta)})"
                        : $"{i.Name} ({PosFormat.Money(i.PriceDelta)})"));
            summaryParts.Add($"{group.Name}: {itemText}");
        }

        var unitPrice = Math.Max(0m, product.Price + totalDelta);
        return (unitPrice, string.Join(" · ", summaryParts));
    }

    /// <summary>
    /// Current price of a cart line. The options are recognized by name in the summary written by
    /// <see cref="ValidateAndPriceSelection"/>, whatever surcharge it shows. False when that selection is no longer valid.
    /// </summary>
    public static bool TryPriceSummary(Product product, string? summary, out decimal unitPrice, out string? currentSummary)
    {
        ArgumentNullException.ThrowIfNull(product);
        unitPrice = 0m;
        currentSummary = null;
        var groups = (product.OptionGroups ?? [])
            .OrderBy(g => g.SortOrder).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => (Group: g, Options: (g.Options ?? []).Where(o => o.IsActive).ToList()))
            .Where(g => g.Options.Count > 0)
            .ToList();

        var selections = new List<(ProductOptionGroup, IReadOnlyList<ProductOptionItem>)>();
        var text = summary?.Trim() ?? string.Empty;
        if (text.Length > 0)
        {
            var match = Regex.Match(text, SummaryPattern(groups), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (!match.Success) return false;
            for (var g = 0; g < groups.Count; g++)
            {
                var names = match.Groups[$"g{g}"].Captures.Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
                if (names.Count > 0)
                    selections.Add((groups[g].Group, groups[g].Options.Where(o => names.Contains(o.Name)).ToList()));
            }
        }

        try
        {
            (unitPrice, var priced) = ValidateAndPriceSelection(product, selections);
            currentSummary = priced.Length == 0 ? null : priced;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // "Group: option (+$ 50), option · Group: option", with every group optional and in display order.
    private static string SummaryPattern(IReadOnlyList<(ProductOptionGroup Group, List<ProductOptionItem> Options)> groups)
    {
        const string surcharge = @"(?: \(\+?\$ [^)]*\))?";
        var parts = groups.Select((g, index) =>
        {
            var option = $"(?<g{index}>{string.Join('|', g.Options.Select(o => Regex.Escape(o.Name)))}){surcharge}";
            var more = g.Group.AllowMultiple ? $"(?:, {option})*" : string.Empty;
            return $"(?:(?:^|(?<!^) · ){Regex.Escape(g.Group.Name)}: {option}{more})?";
        });
        return $"^{string.Concat(parts)}$";
    }

    public static List<ProductOptionGroup> CloneGroups(IEnumerable<ProductOptionGroup>? groups) =>
        (groups ?? []).Select((g, gi) => new ProductOptionGroup
        {
            ProductId = g.ProductId,
            Name = (g.Name ?? string.Empty).Trim(),
            IsRequired = g.IsRequired,
            AllowMultiple = g.AllowMultiple,
            MaxSelections = g.AllowMultiple ? Math.Max(0, g.MaxSelections) : 1,
            SortOrder = g.SortOrder > 0 ? g.SortOrder : gi,
            Options = (g.Options ?? []).Select((o, oi) => new ProductOptionItem
            {
                OptionGroupId = o.OptionGroupId,
                Name = (o.Name ?? string.Empty).Trim(),
                PriceDelta = o.PriceDelta,
                IsActive = o.IsActive,
                SortOrder = o.SortOrder > 0 ? o.SortOrder : oi
            }).ToList()
        }).ToList();
}
