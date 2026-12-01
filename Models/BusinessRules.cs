using System.Text;
using System.Text.RegularExpressions;

namespace GastroApp.Models;

/// <summary>Centralized normalization and validation rules for businesses and branches.</summary>
public static partial class BusinessRules
{
    public const int SlugMinLength = 2;
    public const int SlugMaxLength = 64;
    public const int BranchCodeMinLength = 2;
    public const int BranchCodeMaxLength = 32;
    public const int NameMaxLength = 120;
    public const int AddressMaxLength = 250;

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    public static string NormalizeSlug(string? slug)
    {
        var normalized = (slug ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length < SlugMinLength || normalized.Length > SlugMaxLength || !IdentifierPattern().IsMatch(normalized))
        {
            throw new InvalidOperationException("Ingresá un identificador válido para el negocio (solo letras minúsculas, números y guiones).");
        }

        return normalized;
    }

    public static string SuggestSlug(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var normalized = name.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        var prevDash = false;
        foreach (var ch in normalized)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (ch == ' ' || ch == '-' || ch == '_')
            {
                if (sb.Length > 0 && !prevDash)
                {
                    sb.Append('-');
                    prevDash = true;
                }
            }
        }

        return sb.ToString().Trim('-');
    }

    public static string NormalizeBranchCode(string? code)
    {
        var normalized = (code ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length < BranchCodeMinLength || normalized.Length > BranchCodeMaxLength || !IdentifierPattern().IsMatch(normalized))
        {
            throw new InvalidOperationException("Ingresá un código válido para la sucursal (solo letras minúsculas, números y guiones).");
        }

        return normalized;
    }

    public static string NormalizeBusinessName(string? name)
    {
        var normalized = (name ?? string.Empty).Trim();
        if (normalized.Length == 0 || normalized.Length > NameMaxLength)
        {
            throw new InvalidOperationException("Ingresá el nombre del negocio.");
        }

        return normalized;
    }

    public static string NormalizeBranchName(string? name)
    {
        var normalized = (name ?? string.Empty).Trim();
        if (normalized.Length == 0 || normalized.Length > NameMaxLength)
        {
            throw new InvalidOperationException("Ingresá el nombre de la sucursal.");
        }

        return normalized;
    }

    public static string NormalizeAddress(string? address)
    {
        var normalized = (address ?? string.Empty).Trim();
        if (normalized.Length > AddressMaxLength)
        {
            throw new InvalidOperationException("La dirección de la sucursal no puede superar los 250 caracteres.");
        }

        return normalized;
    }

    public static TaxCondition? ValidateTaxCondition(TaxCondition? taxCondition)
    {
        if (taxCondition.HasValue && !Enum.IsDefined(taxCondition.Value))
        {
            throw new InvalidOperationException("Elegí una condición frente al IVA válida.");
        }

        return taxCondition;
    }

    public static string NormalizeOptionalCuit(string? cuit)
    {
        if (string.IsNullOrWhiteSpace(cuit))
        {
            return string.Empty;
        }

        if (!FiscalRules.TryNormalizeCuit(cuit, out var normalized))
        {
            throw new InvalidOperationException("El CUIT no es válido.");
        }

        return normalized;
    }
}
