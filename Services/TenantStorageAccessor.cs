using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>
/// Circuit-scoped tenant workspace resolver. In PostgreSQL mode it dynamically binds each call to
/// the currently authenticated business and branch (failing closed with an empty read-only workspace
/// when unauthenticated) and enforces plan/module access on write boundaries.
/// </summary>
public class TenantStorageAccessor : ITenantStorageAccessor
{
    private readonly AuthService _authService;
    private readonly DataStorageService _legacyStorage;
    private readonly TenantWorkspaceRegistry? _registry;
    private readonly PlanAccessService? _planAccess;

    public TenantStorageAccessor(
        AuthService authService,
        DataStorageService legacyStorage,
        TenantWorkspaceRegistry? registry = null,
        PlanAccessService? planAccess = null)
    {
        _authService = authService;
        _legacyStorage = legacyStorage;
        _registry = registry;
        _planAccess = planAccess;
    }

    public DataStorageService GetCurrent()
    {
        if (_registry == null)
        {
            return _legacyStorage;
        }

        var businessId = _authService.CurrentBusinessId;
        if (!businessId.HasValue || businessId.Value <= 0)
        {
            return _registry.GetUnauthenticatedWorkspace();
        }

        return _registry.GetOrLoadWorkspace(businessId.Value, _authService.CurrentBranchId);
    }

    public void RequireModuleAccess(AppModule? requiredModule = null)
    {
        if (_planAccess == null)
        {
            return;
        }

        // In PostgreSQL mode always enforce auth + active plan/module; in legacy JSON mode enforce when authenticated.
        if (_registry == null && !_authService.IsAuthenticated)
        {
            return;
        }

        if (requiredModule.HasValue)
        {
            _planAccess.RequireModule(requiredModule.Value);
        }
        else
        {
            _planAccess.RequireActivePlan();
        }
    }
}
