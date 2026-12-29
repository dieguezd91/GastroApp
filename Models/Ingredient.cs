using System.Text.Json.Serialization;

namespace GastroApp.Models;

public class Ingredient : IBranchScoped
{
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; } = 1;

    [JsonIgnore]
    public int BranchId { get; set; } = 1;

    public string Name { get; set; } = string.Empty;
    public string Unit { get; set; } = "kg"; // kg, lt, unidad
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// The recipe whose prepared portions it counts (<see cref="Services.ProductionService"/>). While it is active, using
    /// the recipe takes this stock instead of its ingredients.
    /// </summary>
    public int? RecipeId { get; set; }

    // Control de stock
    public decimal CurrentStock { get; set; } = 0;
    public decimal MinStock { get; set; } = 0;

    [JsonIgnore]
    public Business? Business { get; set; }

    [JsonIgnore]
    public Branch? Branch { get; set; }

    // Indicador visual de stock
    public string StockIndicator
    {
        get
        {
            if (CurrentStock <= 0) return "red";      // Sin stock
            if (CurrentStock <= MinStock) return "yellow"; // Stock bajo
            return "green";                            // Stock OK
        }
    }
}
