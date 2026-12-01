namespace GastroApp.Models;

/// <summary>Represents a culinary business tenant registered in the platform.</summary>
public class Business
{
    public int Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public TaxCondition? TaxCondition { get; set; }
    public string Cuit { get; set; } = string.Empty;
    public PlanTier PlanTier { get; set; } = PlanTier.Recetas;
    public SubscriptionStatus SubscriptionStatus { get; set; } = SubscriptionStatus.Trial;
    public DateTime? TrialEndsAtUtc { get; set; }
    public DateTime? CurrentPeriodEndsAtUtc { get; set; }
    public bool IsActive { get; set; } = true;
    public string? OperationalSettingsJson { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public List<Branch> Branches { get; set; } = new();
}
