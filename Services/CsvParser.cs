using System.Globalization;
using System.Text;

namespace GastroApp.Services;

public sealed record CsvTable(
    char Delimiter,
    IReadOnlyList<string> Headers,
    IReadOnlyList<CsvRow> Rows);

public sealed record CsvRow(
    int LineNumber,
    IReadOnlyDictionary<string, string> Values)
{
    public string Get(params string[] candidateHeaders)
    {
        foreach (var header in candidateHeaders)
        {
            if (Values.TryGetValue(header, out var value))
            {
                return value;
            }
        }

        return string.Empty;
    }
}

/// <summary>Zero-dependency RFC-4180 CSV parser supporting UTF-8 BOM, comma/semicolon delimiters, and normalized Spanish headers.</summary>
public static class CsvParser
{
    public const int MaxDataRows = 2000;

    public static CsvTable Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InvalidOperationException("El archivo CSV está vacío.");
        }

        var text = content[0] == '\uFEFF' ? content[1..] : content;
        var delimiter = DetectDelimiter(text);
        var rawRecords = ParseRecords(text, delimiter);

        var headerIndex = rawRecords.FindIndex(r => r.Fields.Any(f => !string.IsNullOrWhiteSpace(f)));
        if (headerIndex < 0)
        {
            throw new InvalidOperationException("El archivo CSV no contiene encabezados.");
        }

        var headerRecord = rawRecords[headerIndex];
        var headers = new List<string>(headerRecord.Fields.Count);
        for (var i = 0; i < headerRecord.Fields.Count; i++)
        {
            var normalized = NormalizeHeader(headerRecord.Fields[i]);
            headers.Add(string.IsNullOrEmpty(normalized) ? $"col_{i + 1}" : normalized);
        }

        var dataRows = new List<CsvRow>();
        for (var i = headerIndex + 1; i < rawRecords.Count; i++)
        {
            var record = rawRecords[i];
            if (record.Fields.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            if (dataRows.Count >= MaxDataRows)
            {
                throw new InvalidOperationException($"El archivo supera el máximo permitido de {MaxDataRows} filas por importación.");
            }

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var c = 0; c < headers.Count; c++)
            {
                var value = c < record.Fields.Count ? record.Fields[c].Trim() : string.Empty;
                map.TryAdd(headers[c], value);
            }

            dataRows.Add(new CsvRow(record.LineNumber, map));
        }

        if (dataRows.Count == 0)
        {
            throw new InvalidOperationException("El archivo CSV no tiene filas de datos para importar.");
        }

        return new CsvTable(delimiter, headers, dataRows);
    }

    public static string NormalizeHeader(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var decomposed = raw.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var previousWasUnderscore = false;

        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                previousWasUnderscore = false;
            }
            else if ((ch is ' ' or '-' or '_' or '/') && sb.Length > 0 && !previousWasUnderscore)
            {
                sb.Append('_');
                previousWasUnderscore = true;
            }
        }

        return sb.ToString().Trim('_');
    }

    private static char DetectDelimiter(string text)
    {
        var inQuotes = false;
        var semicolons = 0;
        var commas = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < text.Length && text[i + 1] == '"')
                {
                    i++;
                    continue;
                }
                inQuotes = !inQuotes;
                continue;
            }

            if (!inQuotes && (ch == '\r' || ch == '\n'))
            {
                if (semicolons > 0 || commas > 0)
                {
                    break;
                }
                continue;
            }

            if (!inQuotes)
            {
                if (ch == ';') semicolons++;
                else if (ch == ',') commas++;
            }
        }

        return semicolons >= commas && semicolons > 0 ? ';' : ',';
    }

    private sealed record RawRecord(int LineNumber, List<string> Fields);

    private static List<RawRecord> ParseRecords(string text, char delimiter)
    {
        var records = new List<RawRecord>();
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var lineNumber = 1;
        var recordStartLine = 1;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];

            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    if (ch == '\n') lineNumber++;
                    current.Append(ch);
                }

                continue;
            }

            if (ch == '"')
            {
                inQuotes = true;
                continue;
            }

            if (ch == delimiter)
            {
                fields.Add(current.ToString());
                current.Clear();
                continue;
            }

            if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                fields.Add(current.ToString());
                current.Clear();
                records.Add(new RawRecord(recordStartLine, fields));
                fields = new List<string>();
                lineNumber++;
                recordStartLine = lineNumber;
                continue;
            }

            current.Append(ch);
        }

        if (inQuotes)
        {
            throw new InvalidOperationException($"Hay comillas sin cerrar cerca de la línea {recordStartLine}.");
        }

        if (current.Length > 0 || fields.Count > 0)
        {
            fields.Add(current.ToString());
            records.Add(new RawRecord(recordStartLine, fields));
        }

        return records;
    }
}
