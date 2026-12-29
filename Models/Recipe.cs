using System.Text.Json.Serialization;

namespace GastroApp.Models;

public class Recipe : ITenantScoped
{
    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; } = 1;

    public string Name { get; set; } = string.Empty;
    public int Yield { get; set; } = 1; // Porciones / pax que rinde
    public decimal WastePercent { get; set; }
    public DateTime CreatedAt { get; set; } = BusinessClock.Now;
    public List<RecipeIngredient> Ingredients { get; set; } = new();
    public List<RecipeSubRecipe> SubRecipes { get; set; } = new();

    // Helpers calculados (se setean desde el servicio)
    public decimal TotalCost { get; set; }
    public decimal UnitCost { get; set; }
    public bool HasUnknownCost { get; set; }

    // Referencia para cálculo de variación de costo
    public decimal LastCalculatedCost { get; set; }
    public DateTime? LastCalculatedAt { get; set; }

    // Indicador visual: green, yellow, red (basado en variación porcentual)
    public string CostIndicator { get; set; } = "green";

    [JsonIgnore]
    public Business? Business { get; set; }
}
