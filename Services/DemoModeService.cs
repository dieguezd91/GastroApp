using GastroApp.Models;
using Microsoft.Extensions.Options;

namespace GastroApp.Services;

/// <summary>Read-only policy service identifying the public demo tenant, protected accounts, and demo host routing.</summary>
public class DemoModeService
{
    private readonly IOptions<DemoOptions> _options;

    public DemoModeService(IOptions<DemoOptions> options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public DemoModeService(DemoOptions options)
        : this(Microsoft.Extensions.Options.Options.Create(options ?? throw new ArgumentNullException(nameof(options))))
    {
    }

    public DemoOptions Options => _options.Value;

    public bool IsEnabled => _options.Value.Enabled && _options.Value.IsSlugSafe;

    public string NormalizedSlug => _options.Value.NormalizedSlug;

    public bool IsDemoSlug(string? slug)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(slug))
        {
            return false;
        }

        return slug.Trim().Equals(NormalizedSlug, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsDemoBusiness(Business? business) => IsDemoSlug(business?.Slug);

    public bool IsProtectedDemoUser(Business? business, User? user)
    {
        if (!IsDemoBusiness(business) || user == null)
        {
            return false;
        }

        var normalized = string.IsNullOrWhiteSpace(user.NormalizedUsername)
            ? (user.Username ?? string.Empty).Trim().ToLowerInvariant()
            : user.NormalizedUsername.Trim().ToLowerInvariant();

        return normalized.Equals(DemoOptions.DefaultOwnerUsername, StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals(DemoOptions.DefaultCashierUsername, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsDemoUri(string? uriOrHost)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(_options.Value.Host) || string.IsNullOrWhiteSpace(uriOrHost))
        {
            return false;
        }

        var configuredHost = NormalizeHost(_options.Value.Host);
        if (string.IsNullOrEmpty(configuredHost))
        {
            return false;
        }

        string candidateHost;
        if (Uri.TryCreate(uriOrHost, UriKind.Absolute, out var parsedUri))
        {
            candidateHost = parsedUri.Host;
        }
        else
        {
            candidateHost = NormalizeHost(uriOrHost);
        }

        return !string.IsNullOrEmpty(candidateHost) &&
               candidateHost.Equals(configuredHost, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsExternalRegisterUrl =>
        Uri.TryCreate(_options.Value.ProductionAppUrl?.Trim(), UriKind.Absolute, out _);

    public string RegisterUrl
    {
        get
        {
            var prod = (_options.Value.ProductionAppUrl ?? string.Empty).Trim();
            if (Uri.TryCreate(prod, UriKind.Absolute, out _))
            {
                return $"{prod.TrimEnd('/')}/register";
            }

            return "/register";
        }
    }

    private static string NormalizeHost(string raw)
    {
        var trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute))
        {
            return absolute.Host;
        }

        var slashIndex = trimmed.IndexOf('/');
        if (slashIndex >= 0)
        {
            trimmed = trimmed[..slashIndex];
        }

        var colonIndex = trimmed.IndexOf(':');
        return colonIndex >= 0 ? trimmed[..colonIndex] : trimmed;
    }
}
