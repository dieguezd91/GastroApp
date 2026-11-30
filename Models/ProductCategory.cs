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

    [JsonIgnore]
    public Business? Business { get; set; }
}
