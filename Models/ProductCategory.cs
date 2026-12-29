using System.Text.Json.Serialization;

namespace GastroApp.Models;

public class ProductCategory : ITenantScoped
{
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; } = 1;

    public string Name { get; set; } = string.Empty;

    [JsonIgnore]
    public string NormalizedName { get; set; } = string.Empty;

    /// <summary>Where its products are prepared, one of <see cref="BusinessOperationalSettings.PreparationAreas"/>; null is the first one.</summary>
    public string? PreparationArea { get; set; }

    /// <summary>The waiter serves its products without anyone preparing them, so they are not shown in the kitchen.</summary>
    public bool SkipsPreparation { get; set; }

    [JsonIgnore]
    public Business? Business { get; set; }
}
