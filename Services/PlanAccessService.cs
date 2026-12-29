using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Single owner of commercial plan tier, trial expiration, and module feature-gating rules.</summary>
public class PlanAccessService
{
    private readonly AuthService _authService;

    public PlanAccessService(AuthService authService)
    {
        _authService = authService;
    }

    public Business? CurrentBusiness => _authService.CurrentBusiness;
    public PlanTier? CurrentPlan => CurrentBusiness?.PlanTier;
    public bool IsCurrentPlanActive => IsPlanActive(CurrentBusiness);
    public bool IsCurrentTrialExpired => IsTrialExpired(CurrentBusiness);
    public int? TrialDaysRemaining => GetTrialDaysRemaining(CurrentBusiness);

    public bool CanAccess(AppModule module) => CanAccess(CurrentBusiness, module);

    public bool CanAccessPath(string? relativePath)
    {
        var normalized = NormalizeRelativePath(relativePath);
        if (MatchesPrefix(normalized, "settings/billing"))
        {
            return true;
        }

        if (MatchesPrefix(normalized, "settings"))
        {
            return IsCurrentPlanActive;
        }

        var module = ResolveModuleForPath(relativePath);
        return module == null || CanAccess(module.Value);
    }

    public void RequireActivePlan()
    {
        _authService.RequireAuth();
        var business = CurrentBusiness;

        if (business == null || !business.IsActive)
        {
            throw new PlanAccessDeniedException(
                AppModule.RecipesAndCosts,
                PlanTier.Recetas,
                "Tu negocio no se encuentra activo.");
        }

        if (IsTrialExpired(business))
        {
            throw new PlanAccessDeniedException(
                AppModule.RecipesAndCosts,
                PlanTier.Recetas,
                "Tu prueba gratuita de 30 días finalizó. Activá un plan para continuar operando.");
        }

        if (!IsPlanActive(business))
        {
            throw new PlanAccessDeniedException(
                AppModule.RecipesAndCosts,
                business.PlanTier,
                "Tu suscripción requiere regularización para continuar operando.");
        }
    }

    public void RequireModule(AppModule module)
    {
        _authService.RequireAuth();
        var business = CurrentBusiness;
        var requiredPlan = GetRequiredPlan(module);

        if (business == null || !business.IsActive)
        {
            throw new PlanAccessDeniedException(module, requiredPlan, "Tu negocio no se encuentra activo.");
        }

        if (IsTrialExpired(business))
        {
            throw new PlanAccessDeniedException(
                module,
                requiredPlan,
                "Tu prueba gratuita de 30 días finalizó. Activá un plan para continuar operando.");
        }

        if (!IsPlanActive(business))
        {
            throw new PlanAccessDeniedException(
                module,
                requiredPlan,
                "Tu suscripción requiere regularización para continuar usando este módulo.");
        }

        if (business.PlanTier < requiredPlan)
        {
            throw new PlanAccessDeniedException(
                module,
                requiredPlan,
                $"Este módulo requiere el plan {GetPlanDisplayName(requiredPlan)}.");
        }
    }

    public static PlanTier GetRequiredPlan(AppModule module) => module switch
    {
        AppModule.RecipesAndCosts => PlanTier.Recetas,
        AppModule.PosAndCash => PlanTier.Local,
        AppModule.SalonAndProduction => PlanTier.Salon,
        _ => PlanTier.Salon
    };

    public static string GetPlanDisplayName(PlanTier plan) => plan switch
    {
        PlanTier.Recetas => "Recetas y Costos",
        PlanTier.Local => "Local en Marcha",
        PlanTier.Salon => "Salón y Producción",
        _ => plan.ToString()
    };

    public static bool IsPlanActive(Business? business, DateTime? utcNow = null)
    {
        if (business == null || !business.IsActive)
        {
            return false;
        }

        var now = utcNow ?? DateTime.UtcNow;
        return business.SubscriptionStatus switch
        {
            SubscriptionStatus.Active => !business.CurrentPeriodEndsAtUtc.HasValue || now < business.CurrentPeriodEndsAtUtc.Value,
            SubscriptionStatus.Trial => business.TrialEndsAtUtc.HasValue && now < business.TrialEndsAtUtc.Value,
            SubscriptionStatus.PastDue => false,
            SubscriptionStatus.Suspended => false,
            _ => false
        };
    }

    public static bool IsTrialExpired(Business? business, DateTime? utcNow = null)
    {
        if (business == null || business.SubscriptionStatus != SubscriptionStatus.Trial)
        {
            return false;
        }

        var now = utcNow ?? DateTime.UtcNow;
        return !business.TrialEndsAtUtc.HasValue || now >= business.TrialEndsAtUtc.Value;
    }

    public static int? GetTrialDaysRemaining(Business? business, DateTime? utcNow = null)
    {
        if (business == null || business.SubscriptionStatus != SubscriptionStatus.Trial || !business.TrialEndsAtUtc.HasValue)
        {
            return null;
        }

        var now = utcNow ?? DateTime.UtcNow;
        var remaining = business.TrialEndsAtUtc.Value - now;
        if (remaining <= TimeSpan.Zero)
        {
            return 0;
        }

        return (int)Math.Ceiling(remaining.TotalDays);
    }

    public static bool CanAccess(Business? business, AppModule module, DateTime? utcNow = null)
    {
        if (!IsPlanActive(business, utcNow))
        {
            return false;
        }

        return business!.PlanTier >= GetRequiredPlan(module);
    }

    public static AppModule? ResolveModuleForPath(string? relativePath)
    {
        var pathOnly = NormalizeRelativePath(relativePath);
        if (string.IsNullOrEmpty(pathOnly))
        {
            return null;
        }

        if (MatchesPrefix(pathOnly, "recipes") ||
            MatchesPrefix(pathOnly, "ingredients") ||
            MatchesPrefix(pathOnly, "stock/count") ||
            MatchesPrefix(pathOnly, "products") ||
            MatchesPrefix(pathOnly, "product-categories") ||
            MatchesPrefix(pathOnly, "suppliers") ||
            MatchesPrefix(pathOnly, "invoices") ||
            MatchesPrefix(pathOnly, "purchasing"))
        {
            return AppModule.RecipesAndCosts;
        }

        if (MatchesPrefix(pathOnly, "sales") ||
            MatchesPrefix(pathOnly, "cash") ||
            MatchesPrefix(pathOnly, "summary") ||
            MatchesPrefix(pathOnly, "reports") ||
            MatchesPrefix(pathOnly, "expenses"))
        {
            return AppModule.PosAndCash;
        }

        if (MatchesPrefix(pathOnly, "waiter") || MatchesPrefix(pathOnly, "kitchen") || MatchesPrefix(pathOnly, "orders")
            || MatchesPrefix(pathOnly, "salon") || MatchesPrefix(pathOnly, "takeaway") || MatchesPrefix(pathOnly, "customers") || MatchesPrefix(pathOnly, "production"))
        {
            return AppModule.SalonAndProduction;
        }

        return null;
    }

    private static string NormalizeRelativePath(string? relativePath)
    {
        var normalized = (relativePath ?? string.Empty).Trim().TrimStart('/').ToLowerInvariant();
        return string.IsNullOrEmpty(normalized)
            ? string.Empty
            : normalized.Split('?', '#')[0].TrimEnd('/');
    }

    private static bool MatchesPrefix(string path, string prefix)
        => path.Equals(prefix, StringComparison.Ordinal) ||
           path.StartsWith(prefix + "/", StringComparison.Ordinal);
}
