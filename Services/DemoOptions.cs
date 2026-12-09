namespace GastroApp.Services;

/// <summary>Configuration for the public interactive demo tenant and subdomain routing.</summary>
public sealed class DemoOptions
{
    public const string SectionName = "Demo";

    public const string DefaultOwnerUsername = "demo-admin";
    public const string DefaultCashierUsername = "demo-cajero";
    public const string DefaultOwnerPin = "1234";
    public const string DefaultCashierPin = "5678";
    public const string DemoCuit = "30716253410";

    public bool Enabled { get; set; }
    public string Host { get; set; } = string.Empty;
    public string BusinessSlug { get; set; } = "demo";
    public string BusinessName { get; set; } = "Mandil Bistró (Demo)";
    public int ResetIntervalMinutes { get; set; } = 120;
    public int ManualResetCooldownSeconds { get; set; } = 15;
    public string ProductionAppUrl { get; set; } = string.Empty;

    public string NormalizedSlug
    {
        get
        {
            var trimmed = (BusinessSlug ?? string.Empty).Trim().ToLowerInvariant();
            return string.IsNullOrEmpty(trimmed) ? "demo" : trimmed;
        }
    }

    public bool IsSlugSafe =>
        !string.IsNullOrWhiteSpace(NormalizedSlug) &&
        !string.Equals(NormalizedSlug, TenantService.DefaultBusinessSlug, StringComparison.OrdinalIgnoreCase);
}
