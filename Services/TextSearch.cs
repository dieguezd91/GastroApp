using System.Globalization;
using System.Text;

namespace GastroApp.Services;

/// <summary>Searches as people type on a phone: without accents and in any case.</summary>
public static class TextSearch
{
    public static bool Matches(string? text, string? query) => string.IsNullOrWhiteSpace(query)
        || text is not null && Plain(text).Contains(Plain(query.Trim()), StringComparison.OrdinalIgnoreCase);

    private static string Plain(string text) =>
        string.Concat(text.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
}
