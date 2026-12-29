using System.Text.Json.Serialization;

namespace GastroApp.Models;

/// <summary>
/// A batch of something prepared before it is sold: planned, then finished with what came out. Quantities are portions
/// of its recipe. Finishing it takes the ingredients out of the stock and adds the prepared portions.
/// </summary>
public class ProductionOrder : IBranchScoped
{
    public const int MaxNotesLength = 200;

    public int Id { get; set; }

    [JsonIgnore]
    public int BusinessId { get; set; }

    [JsonIgnore]
    public int BranchId { get; set; }

    /// <summary>Confirming again after a failure stores it once.</summary>
    public Guid ClientOperationId { get; set; }

    public int RecipeId { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>The ingredient that keeps the stock of what is prepared.</summary>
    public int IngredientId { get; set; }

    public DateOnly Day { get; set; }
    /// <summary>The portions the ingredients are for.</summary>
    public decimal Quantity { get; set; }
    /// <summary>The portions that came out. Null while it is still to be prepared.</summary>
    public decimal? Obtained { get; set; }
    /// <summary>What the ingredients cost when it was finished. Null when some price was unknown.</summary>
    public decimal? Cost { get; set; }
    public string? Notes { get; set; }

    public DateTime CreatedAt { get; set; }
    public int UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public DateTime? FinishedAt { get; set; }
    public string? FinishedBy { get; set; }
    /// <summary>Taken off the list, or undone after it was finished.</summary>
    public DateTime? CancelledAt { get; set; }

    [JsonIgnore]
    public bool IsPending => FinishedAt == null && CancelledAt == null;
}

/// <summary>What is known of something prepared in advance.</summary>
/// <param name="Ordered">Portions that the orders for other days will take, up to the asked day.</param>
/// <param name="Planned">Portions still to be prepared.</param>
public sealed record StockedRecipe(int RecipeId, Ingredient Stock, decimal Ordered, decimal Planned)
{
    /// <summary>What is missing to cover the orders and keep the minimum.</summary>
    public decimal Missing => Math.Max(0m, Math.Ceiling(Ordered + Stock.MinStock - Stock.CurrentStock - Planned));
}

public sealed record ProductionIngredient(string Name, string Unit, decimal Needed, decimal Available)
{
    public bool IsShort => Needed > Available;
}
