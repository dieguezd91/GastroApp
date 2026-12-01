using System.Text.Json.Serialization;

namespace GastroApp.Models;

public class RecipeIngredient
{
    [JsonIgnore]
    public int Id { get; set; }

    public int RecipeId { get; set; }
    public int IngredientId { get; set; }
    public string IngredientName { get; set; } = string.Empty; // Desnormalizado para display
    public decimal Quantity { get; set; }
    public string Unit { get; set; } = string.Empty;
    public decimal WastePercent { get; set; }

    // Precio y subtotal (calculados, no persistidos necesariamente)
    public decimal UnitPrice { get; set; }
    public decimal Subtotal { get; set; }

    [JsonIgnore]
    public bool HasUnknownCost { get; set; }

    [JsonIgnore]
    public Recipe? Recipe { get; set; }

    [JsonIgnore]
    public Ingredient? Ingredient { get; set; }
}
