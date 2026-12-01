namespace GastroApp.Models;

/// <summary>Summary of unknown-cost lines (missing price, incompatible unit, or uncosted subrecipe) for a recipe.</summary>
public sealed record RecipeCostDiagnostics(
    bool HasUnknownCost,
    int UnknownLineCount,
    IReadOnlyList<string> UnknownCostReasons);

/// <summary>Pure math and validation helpers for recipe preparation waste (merma) and effective yield.</summary>
public static class RecipeCostMath
{
    public const decimal MaxWastePercentExclusive = 100m;

    public static void ValidateWastePercent(decimal wastePercent, string label)
    {
        if (wastePercent < 0m || wastePercent >= MaxWastePercentExclusive)
            throw new InvalidOperationException($"{label} debe estar entre 0% y 99,99%.");
    }

    public static decimal ApplyWaste(decimal netQuantity, decimal wastePercent)
    {
        ValidateWastePercent(wastePercent, "El porcentaje de merma");
        if (netQuantity <= 0m || wastePercent == 0m) return netQuantity;
        return netQuantity / (1m - wastePercent / 100m);
    }

    public static decimal EffectiveYield(int yield, decimal recipeWastePercent)
    {
        ValidateWastePercent(recipeWastePercent, "La merma de la receta");
        var baseYield = Math.Max(yield, 1);
        return recipeWastePercent == 0m ? baseYield : baseYield * (1m - recipeWastePercent / 100m);
    }
}
