using System.Text.Json.Serialization;

namespace GastroApp.Models;

// Captured in the ingredient's stock unit at the time of successful deduction.
public class SaleStockConsumption
{
    [JsonIgnore]
    public int Id { get; set; }

    [JsonIgnore]
    public int? SaleId { get; set; }

    [JsonIgnore]
    public int? SaleItemId { get; set; }

    public int IngredientId { get; set; }
    public decimal Quantity { get; set; }
    public string Unit { get; set; } = string.Empty;
}
