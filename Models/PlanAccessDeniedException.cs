namespace GastroApp.Models;

/// <summary>Thrown when a tenant attempts to access a module not included in its active subscription plan.</summary>
public class PlanAccessDeniedException : UnauthorizedAccessException
{
    public AppModule Module { get; }
    public PlanTier RequiredPlan { get; }

    public PlanAccessDeniedException(AppModule module, PlanTier requiredPlan, string message)
        : base(message)
    {
        Module = module;
        RequiredPlan = requiredPlan;
    }
}
