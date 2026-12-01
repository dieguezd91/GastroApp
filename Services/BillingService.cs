using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Circuit-scoped billing facade enforcing ManageBilling RBAC and refreshing auth tenant context.</summary>
public class BillingService
{
    private readonly AuthService _authService;
    private readonly BillingSubscriptionService _subscriptionService;

    public BillingService(AuthService authService, BillingSubscriptionService subscriptionService)
    {
        _authService = authService;
        _subscriptionService = subscriptionService;
    }

    public Task<BillingOverview> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        var (businessId, _) = RequireAuthorizedActor();
        return _subscriptionService.GetOverviewAsync(businessId, cancellationToken);
    }

    public async Task<CheckoutStartResult> StartCheckoutAsync(
        PlanTier targetTier,
        BillingCycle cycle,
        string payerEmail,
        CancellationToken cancellationToken = default)
    {
        var (businessId, userId) = RequireAuthorizedActor();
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
        var cancelled = await _subscriptionService.CancelSubscriptionAsync(
            businessId,
            userId,
            subscriptionId,
            cancellationToken).ConfigureAwait(false);
        _authService.RefreshContext();
        return cancelled;
    }

    public async Task<BillingReconcileResult> ReconcileReturnAsync(
        string? externalReference,
        string? preapprovalId,
        CancellationToken cancellationToken = default)
    {
        var (businessId, _) = RequireAuthorizedActor();
        var result = await _subscriptionService.ReconcileReturnAsync(
            businessId,
            externalReference,
            preapprovalId,
            cancellationToken).ConfigureAwait(false);
        if (result.Updated)
        {
            _authService.RefreshContext();
        }
        return result;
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
