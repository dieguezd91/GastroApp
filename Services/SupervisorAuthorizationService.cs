using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

/// <summary>
/// Resolves tenant-scoped PIN operator lists and verifies supervisor PIN authorization
/// across both PostgreSQL and local JSON persistence modes.
/// </summary>
public class SupervisorAuthorizationService
{
    private readonly Func<DataStorageService> _getStorage;
    private readonly AuthService? _authService;
    private readonly TenantUserService? _tenantUserService;
    private DataStorageService _storage => _getStorage();

    public SupervisorAuthorizationService(DataStorageService storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _getStorage = () => storage;
    }

    [ActivatorUtilitiesConstructor]
    public SupervisorAuthorizationService(
        ITenantStorageAccessor storageAccessor,
        AuthService authService,
        TenantUserService? tenantUserService = null)
    {
        ArgumentNullException.ThrowIfNull(storageAccessor);
        ArgumentNullException.ThrowIfNull(authService);
        _authService = authService;
        _getStorage = storageAccessor.GetCurrent;
        _tenantUserService = tenantUserService;
    }

    public async Task<IReadOnlyList<PinOperatorInfo>> GetPinOperatorsAsync(CancellationToken cancellationToken = default)
    {
        var businessId = _authService?.CurrentBusinessId ?? 0;
        if (_tenantUserService != null && businessId > 0)
        {
            return await _tenantUserService.GetPinOperatorsAsync(businessId, cancellationToken).ConfigureAwait(false);
        }

        return _storage.Users
            .Where(u => u != null && u.IsActive && !string.IsNullOrWhiteSpace(u.PinHash))
            .OrderBy(u => u.Username)
            .Select(u => new PinOperatorInfo(u.Id, u.Username, u.Role))
            .ToList();
    }

    public async Task<User?> VerifySupervisorPinAsync(
        string pin,
        int? supervisorUserId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TenantUserService.TryNormalizePin(pin, out var normalizedPin))
        {
            return null;
        }

        var businessId = _authService?.CurrentBusinessId ?? 0;
        if (_tenantUserService != null && businessId > 0)
        {
            return await _tenantUserService
                .VerifySupervisorPinAsync(businessId, normalizedPin, supervisorUserId, cancellationToken)
                .ConfigureAwait(false);
        }

        var candidates = _storage.Users
            .Where(u => u != null &&
                u.IsActive &&
                !string.IsNullOrWhiteSpace(u.PinHash) &&
                (!supervisorUserId.HasValue || u.Id == supervisorUserId.Value) &&
                RolePermissions.HasPermission(u.Role, Permission.AuthorizeSupervisorAction))
            .OrderBy(u => u.Id);

        foreach (var candidate in candidates)
        {
            if (BCrypt.Net.BCrypt.Verify(normalizedPin, candidate.PinHash))
            {
                return candidate;
            }
        }

        return null;
    }
}
