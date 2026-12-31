using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Circuit-scoped billing facade enforcing ManageBilling RBAC and refreshing auth tenant context.</summary>
public class BillingService
{
    private readonly AuthService _authService;
    private readonly BillingSubscriptionService? _subscriptionService;
    private readonly DemoModeService? _demoMode;

    public BillingService(
        AuthService authService,
        BillingSubscriptionService? subscriptionService = null,
        DemoModeService? demoMode = null)
    {
        _authService = authService;
        _subscriptionService = subscriptionService;
        _demoMode = demoMode;
    }

    public Task<BillingOverview> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        var (businessId, _) = RequireAuthorizedActor();
        if (_subscriptionService == null)
        {
            return Task.FromResult(new BillingOverview(
                _authService.CurrentBusiness,
                null,
                Array.Empty<BusinessSubscription>(),
                IsPersistenceAvailable: false,
                IsBillingEnabled: false,
                IsCheckoutConfigured: false,
                SupportContactUrl: "https://mandilapp.com/#planes"));
        }

        return _subscriptionService.GetOverviewAsync(businessId, cancellationToken);
    }

    public Task<PlanChangeCredit> GetPlanChangeCreditAsync(CancellationToken cancellationToken = default)
    {
        var (businessId, _) = RequireAuthorizedActor();
        return _subscriptionService == null
            ? Task.FromResult(PlanChangeCredit.None)
            : _subscriptionService.GetPlanChangeCreditAsync(businessId, cancellationToken);
    }

    public async Task<CheckoutStartResult> StartCheckoutAsync(
        PlanTier targetTier,
        BillingCycle cycle,
        string payerEmail,
        CancellationToken cancellationToken = default)
    {
        var (businessId, userId) = RequireAuthorizedActor();
        EnsureNotDemoBusiness();
        if (_subscriptionService == null)
        {
            throw new InvalidOperationException("La facturación online requiere PostgreSQL configurado.");
        }

        var result = await _subscriptionService.StartCheckoutAsync(
            businessId,
            userId,
            targetTier,
            cycle,
            payerEmail,
            cancellationToken).ConfigureAwait(false);
        _authService.RefreshContext();
        return result;
    }

    public async Task<BusinessSubscription> CancelSubscriptionAsync(
        int subscriptionId,
        CancellationToken cancellationToken = default)
    {
        var (businessId, userId) = RequireAuthorizedActor();
        EnsureNotDemoBusiness();
        if (_subscriptionService == null)
        {
            throw new InvalidOperationException("La facturación online requiere PostgreSQL configurado.");
        }

        var cancelled = await _subscriptionService.CancelSubscriptionAsync(
            businessId,
            userId,
            subscriptionId,
            cancellationToken).ConfigureAwait(false);
        _authService.RefreshContext(notify: true);
        return cancelled;
    }

    public async Task<BillingReconcileResult> ReconcileReturnAsync(
        string? externalReference,
        string? preapprovalId,
        CancellationToken cancellationToken = default)
    {
        var (businessId, _) = RequireAuthorizedActor();
        EnsureNotDemoBusiness();
        if (_subscriptionService == null)
        {
            return new BillingReconcileResult(false, null, "La facturación online requiere PostgreSQL configurado.");
        }

        var result = await _subscriptionService.ReconcileReturnAsync(
            businessId,
            externalReference,
            preapprovalId,
            cancellationToken).ConfigureAwait(false);
        if (result.Updated)
        {
            _authService.RefreshContext(notify: true);
        }
        return result;
    }

    private void EnsureNotDemoBusiness()
    {
        if (_demoMode?.IsDemoBusiness(_authService.CurrentBusiness) == true)
        {
            throw new InvalidOperationException(
                "En el modo demo no se procesan cobros reales. Creá tu negocio gratis por 30 días para activar un plan.");
        }
    }

    private (int BusinessId, int UserId) RequireAuthorizedActor()
    {
        _authService.RequirePermission(Permission.ManageBilling);
        var user = _authService.CurrentUser;
        var businessId = _authService.CurrentBusinessId;
        if (user == null || !businessId.HasValue || businessId.Value <= 0)
        {
            throw new UnauthorizedAccessException("No hay un negocio activo en la sesión actual.");
        }

        return (businessId.Value, user.Id);
    }
}
