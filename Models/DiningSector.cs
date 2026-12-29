namespace GastroApp.Models;

/// <summary>Part of the dining room with its tables. Names are unique in the whole business: people call a table by its name.</summary>
public sealed class DiningSector
{
    public const string DefaultName = "Salón";
    public const int MaxTables = 300;

    public string Name { get; set; } = string.Empty;
    public List<string> Tables { get; set; } = new();

    /// <summary>One sector per line: <c>Salón: 1-12, Barra 1</c>. A line without a sector belongs to the default one.</summary>
    public static List<DiningSector> Parse(string? text)
    {
        var sectors = new List<DiningSector>();
        foreach (var line in (text ?? string.Empty).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf(':');
            var name = separator < 0 ? string.Empty : line[..separator].Trim();
            sectors.Add(new DiningSector
            {
                Name = name.Length == 0 ? DefaultName : name,
                Tables = line[(separator + 1)..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .SelectMany(Expand).ToList()
            });
        }
        return sectors;
    }

    public static string Format(IEnumerable<DiningSector> sectors) =>
        string.Join('\n', sectors.Select(s => $"{s.Name}: {string.Join(", ", Compact(s.Tables))}"));

    /// <summary>Joins repeated sectors and drops blanks; throws when a table is repeated or a limit is exceeded.</summary>
    internal static List<DiningSector> Clean(IEnumerable<DiningSector>? sectors)
    {
        var clean = (sectors ?? []).GroupBy(s => s.Name?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(g => new DiningSector
            {
                Name = g.Key.Length == 0 ? DefaultName : g.Key,
                Tables = g.SelectMany(s => s.Tables ?? []).Select(t => t?.Trim() ?? string.Empty).Where(t => t.Length > 0).ToList()
            }).Where(s => s.Tables.Count > 0).ToList();

        var tables = clean.SelectMany(s => s.Tables).ToList();
        if (tables.Count > MaxTables)
            throw new InvalidOperationException($"Se pueden cargar hasta {MaxTables} mesas.");
        if (tables.Concat(clean.Select(s => s.Name)).Any(t => t.Length > Order.MaxReferenceLength))
            throw new InvalidOperationException($"El nombre de una mesa o de un sector no puede superar los {Order.MaxReferenceLength} caracteres.");
        var repeated = tables.GroupBy(TableAccount.KeyOf).FirstOrDefault(g => g.Count() > 1);
        if (repeated != null)
            throw new InvalidOperationException($"La mesa «{repeated.First()}» está repetida. Cada mesa necesita un nombre distinto, también entre sectores.");
        return clean;
    }

    // "1-12" is twelve tables. A longer range is left as text, so a typo does not create thousands.
    private static IEnumerable<string> Expand(string text)
    {
        var ends = text.Split('-', StringSplitOptions.TrimEntries);
        return ends.Length == 2 && int.TryParse(ends[0], out var from) && int.TryParse(ends[1], out var to)
            && from >= 0 && from <= to && to - from < MaxTables
                ? Enumerable.Range(from, to - from + 1).Select(n => n.ToString())
                : [text];
    }

    private static IEnumerable<string> Compact(List<string> tables)
    {
        for (var i = 0; i < tables.Count;)
        {
            var last = i;
            if (IsNumber(tables[i], out var first))
                while (last + 1 < tables.Count && IsNumber(tables[last + 1], out var next) && next == first + last + 1 - i)
                    last++;
            if (last - i < 2)
            {
                yield return tables[i++];
                continue;
            }
            yield return $"{tables[i]}-{tables[last]}";
            i = last + 1;
        }
    }

    // "01" is a name, not the number 1: a range would lose the zero.
    private static bool IsNumber(string text, out int number) => int.TryParse(text, out number) && number >= 0 && number.ToString() == text;
}
