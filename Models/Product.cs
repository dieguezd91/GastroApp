using System.Text.Json.Serialization;

namespace GastroApp.Models;

public class Product : ITenantScoped
{
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; } = 1;

    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public decimal? Cost { get; set; }
    public int? CategoryId { get; set; }
    public int? RecipeId { get; set; }
    public bool IsActive { get; set; } = true;
    public List<ProductOptionGroup> OptionGroups { get; set; } = new();

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public ProductCategory? Category { get; set; }

    [JsonIgnore]
    public Recipe? Recipe { get; set; }

    public decimal Margin
    {
        get
        {
            if (!Cost.HasValue || Cost.Value == 0) return 0;
            return ((Price - Cost.Value) / Price) * 100;
        }
    }

    public string MarginColor
    {
        get
        {
            if (!Cost.HasValue) return "gray";
            var margin = Margin;
            if (margin < 0) return "red";
            if (margin < 30) return "orange";
            return "green";
        }
    }
}
