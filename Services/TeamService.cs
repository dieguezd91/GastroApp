using GastroApp.Models;

namespace GastroApp.Services;

public sealed record TeamOverview(
    IReadOnlyList<User> Members,
    IReadOnlyList<UserSession> ActiveSessions,
    int CurrentUserId,
    bool IsOwnerLevel,
    bool IsPersistenceAvailable);

/// <summary>Circuit-scoped team and session management facade enforcing ManageTeam RBAC and active-plan gating.</summary>
public class TeamService
{
    private readonly AuthService _authService;
    private readonly PlanAccessService _planAccess;
    private readonly TenantUserService? _tenantUserService;
    private readonly IAuthSessionStore? _sessionStore;
    private readonly DemoModeService? _demoMode;

    public TeamService(
        AuthService authService,
        PlanAccessService planAccess,
        TenantUserService? tenantUserService = null,
        IAuthSessionStore? sessionStore = null,
        DemoModeService? demoMode = null)
    {
        _authService = authService;
        _planAccess = planAccess;
        _tenantUserService = tenantUserService;
        _sessionStore = sessionStore;
        _demoMode = demoMode;
    }

    public bool IsPersistenceAvailable =>
        _tenantUserService != null && _sessionStore is PostgresAuthSessionStore;

    public async Task<TeamOverview> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        var (businessId, actor) = RequireAuthorizedActor();
        if (!IsPersistenceAvailable)
        {
            return new TeamOverview(
                Array.Empty<User>(),
                Array.Empty<UserSession>(),
                actor.Id,
                RolePermissions.IsOwnerLevel(actor.Role),
                IsPersistenceAvailable: false);
        }

        var members = await _tenantUserService!.GetUsersAsync(businessId, cancellationToken).ConfigureAwait(false);
        var sessions = await _tenantUserService.GetActiveSessionsAsync(businessId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return new TeamOverview(
            members,
            sessions,
            actor.Id,
            RolePermissions.IsOwnerLevel(actor.Role),
            IsPersistenceAvailable: true);
    }

    public async Task<User> CreateMemberAsync(
        string username,
        string password,
        UserRole role,
        string? displayName = null,
        string? pin = null,
        CancellationToken cancellationToken = default)
    {
        var (businessId, actor) = RequireAuthorizedActor();
        var userService = RequirePostgresUserService();
        return await userService.CreateUserAsync(
            businessId,
            username,
            password,
            role,
            displayName,
            _authService.CurrentBranchId,
            pin,
            actor,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task ChangeRoleAsync(
        int targetUserId,
        UserRole newRole,
        CancellationToken cancellationToken = default)
    {
        var (businessId, actor) = RequireAuthorizedActor();
        var userService = RequirePostgresUserService();
        await EnsureDemoTargetMutableAsync(userService, businessId, targetUserId, cancellationToken).ConfigureAwait(false);
        await userService.ChangeRoleAsync(businessId, targetUserId, newRole, actor, cancellationToken)
            .ConfigureAwait(false);
        if (targetUserId == actor.Id)
        {
            _authService.RefreshContext(notify: true);
        }
    }

    public async Task SetActiveAsync(
        int targetUserId,
        bool isActive,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var (businessId, actor) = RequireAuthorizedActor();
        var userService = RequirePostgresUserService();
        await EnsureDemoTargetMutableAsync(userService, businessId, targetUserId, cancellationToken).ConfigureAwait(false);
        await userService.SetUserActiveAsync(businessId, targetUserId, isActive, actor, reason, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task ResetPasswordAsync(
        int targetUserId,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        var (businessId, actor) = RequireAuthorizedActor();
        var userService = RequirePostgresUserService();
        await EnsureDemoTargetMutableAsync(userService, businessId, targetUserId, cancellationToken).ConfigureAwait(false);
        await userService.ResetPasswordAsync(businessId, targetUserId, newPassword, actor, cancellationToken)
            .ConfigureAwait(false);
        if (targetUserId == actor.Id)
        {
            _authService.RefreshContext(notify: true);
        }
    }

    public async Task SetPinAsync(
        int targetUserId,
        string? pin,
        CancellationToken cancellationToken = default)
    {
        var (businessId, actor) = RequireAuthorizedActor();
        var userService = RequirePostgresUserService();
        await EnsureDemoTargetMutableAsync(userService, businessId, targetUserId, cancellationToken).ConfigureAwait(false);
        await userService.SetPinAsync(businessId, targetUserId, pin, actor, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RevokeSessionAsync(
        Guid sessionId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var (businessId, actor) = RequireAuthorizedActor();
        var userService = RequirePostgresUserService();
        await userService.RevokeSessionAsync(businessId, sessionId, actor, reason, cancellationToken)
            .ConfigureAwait(false);
        if (_authService.CurrentSessionId == sessionId)
        {
            _authService.RefreshContext(notify: true);
        }
    }

    public async Task RevokeAllUserSessionsAsync(
        int targetUserId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var (businessId, actor) = RequireAuthorizedActor();
        var userService = RequirePostgresUserService();
        await EnsureDemoTargetMutableAsync(userService, businessId, targetUserId, cancellationToken).ConfigureAwait(false);
        await userService.RevokeUserSessionsAsync(businessId, targetUserId, actor, reason, cancellationToken)
            .ConfigureAwait(false);
        if (targetUserId == actor.Id)
        {
            _authService.RefreshContext(notify: true);
        }
    }

    private async Task EnsureDemoTargetMutableAsync(
        TenantUserService userService,
        int businessId,
        int targetUserId,
        CancellationToken cancellationToken)
    {
        var currentBusiness = _authService.CurrentBusiness;
        if (_demoMode?.IsDemoBusiness(currentBusiness) != true)
        {
            return;
        }

        var users = await userService.GetUsersAsync(businessId, cancellationToken).ConfigureAwait(false);
        var target = users.FirstOrDefault(u => u.Id == targetUserId);
        if (_demoMode.IsProtectedDemoUser(currentBusiness, target))
        {
            throw new InvalidOperationException("Las cuentas base de la demo no se pueden modificar ni desactivar.");
        }
    }

    private (int BusinessId, User Actor) RequireAuthorizedActor()
    {
        _planAccess.RequireActivePlan();
        _authService.RequirePermission(Permission.ManageTeam);
        var actor = _authService.CurrentUser;
        var businessId = _authService.CurrentBusinessId;
        if (actor == null || !businessId.HasValue || businessId.Value <= 0)
        {
            throw new UnauthorizedAccessException("No hay un negocio activo en la sesión actual.");
        }

        return (businessId.Value, actor);
    }

    private TenantUserService RequirePostgresUserService()
    {
        if (!IsPersistenceAvailable || _tenantUserService == null)
        {
            throw new InvalidOperationException("La gestión de equipo y sesiones requiere PostgreSQL configurado.");
        }

        return _tenantUserService;
    }
}
