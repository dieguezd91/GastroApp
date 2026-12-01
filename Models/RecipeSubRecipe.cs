using System.Text.Json.Serialization;

namespace GastroApp.Models;

/// <summary>Subrecipe reference used inside a parent recipe, measured in portions of the referenced subrecipe.</summary>
public class RecipeSubRecipe
{
    [JsonIgnore]
    public int Id { get; set; }

    public int RecipeId { get; set; }
    public int SubRecipeId { get; set; }
    public string SubRecipeName { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal WastePercent { get; set; }

    public decimal UnitCost { get; set; }
    public decimal Subtotal { get; set; }

    [JsonIgnore]
    public bool HasUnknownCost { get; set; }

    [JsonIgnore]
    public Recipe? Recipe { get; set; }

    [JsonIgnore]
    public Recipe? SubRecipe { get; set; }
}
