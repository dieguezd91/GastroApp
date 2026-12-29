using GastroApp.Data;
using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

public class AuthService
{
    private readonly UserService? _userService;
    private readonly DataStorageService? _legacyStorage;
    private readonly IAuthSessionStore? _sessionStore;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private int? _currentUserId;
    private string? _loginUsername;
    private string? _loginPasswordHash;
    private Guid? _currentSessionId;
    private bool _loggedOutInCircuit;

    // A single render reads CurrentUser/CurrentBusiness dozens of times; against a remote database each read
    // was a round-trip. The resolved context is reused briefly, so revocations still apply within seconds.
    internal static readonly TimeSpan RemoteContextCacheDuration = TimeSpan.FromSeconds(3);
    private AuthSessionContext? _cachedContext;
    private DateTime _cachedContextAtUtc;

    // While the database is out of reach nobody can be checked again: whoever was already working keeps the screen
    // for this long, so that a short outage does not end the session.
    internal static readonly TimeSpan OutageTolerance = TimeSpan.FromMinutes(15);
    private DateTime _confirmedAtUtc;

    public event Action? OnAuthStateChanged;

    public AuthService(
        UserService userService,
        IAuthSessionStore? sessionStore = null,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        _userService = userService;
        _sessionStore = sessionStore;
        _httpContextAccessor = httpContextAccessor;
    }

    [ActivatorUtilitiesConstructor]
    public AuthService(
        DataStorageService legacyStorage,
        IAuthSessionStore? sessionStore = null,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        _legacyStorage = legacyStorage;
        _sessionStore = sessionStore;
        _httpContextAccessor = httpContextAccessor;
    }

    public User? CurrentUser => ResolveCurrentContext()?.User;
    public Business? CurrentBusiness => ResolveCurrentContext()?.Business;
    public bool IsAuthenticated => CurrentUser != null;
    public int? CurrentBusinessId => CurrentUser?.BusinessId;
    public int? CurrentBranchId => ResolveCurrentContext()?.BranchId;
    public Guid? CurrentSessionId => CurrentUser != null ? _currentSessionId : null;

    private AuthSessionContext? ResolveCurrentContext()
    {
        if (_currentSessionId.HasValue && _sessionStore != null)
        {
            var cacheable = _sessionStore is PostgresAuthSessionStore;
            if (cacheable && _cachedContext != null &&
                DateTime.UtcNow - _cachedContextAtUtc < RemoteContextCacheDuration)
            {
                return _cachedContext;
            }

            AuthSessionContext? context;
            try
            {
                context = _sessionStore.ResolveSessionContext(_currentSessionId.Value);
                _confirmedAtUtc = DateTime.UtcNow;
            }
            catch (DatabaseUnavailableException) when (_cachedContext != null && DateTime.UtcNow - _confirmedAtUtc < OutageTolerance)
            {
                _cachedContextAtUtc = DateTime.UtcNow;
                return _cachedContext;
            }

            var sessionUser = context?.User;
            if (sessionUser == null || sessionUser.Id <= 0 || !sessionUser.IsActive
                || string.IsNullOrWhiteSpace(sessionUser.Username)
                || sessionUser.Username != _loginUsername
                || sessionUser.PasswordHash != _loginPasswordHash)
            {
                _sessionStore.RevokeSession(_currentSessionId.Value, "Identidad invalidada");
                ClearIdentity();
                return null;
            }

            if (cacheable)
            {
                _cachedContext = context;
                _cachedContextAtUtc = DateTime.UtcNow;
            }

            return context;
        }

        if (_currentUserId.HasValue)
        {
            var user = FindLegacyUserById(_currentUserId.Value);
            if (user == null || user.Id <= 0 || !user.IsActive
                || string.IsNullOrWhiteSpace(user.Username)
                || user.Username != _loginUsername
                || user.PasswordHash != _loginPasswordHash)
            {
                // Lazy invalidation must not notify/re-enter components during rendering.
                ClearIdentity();
                return null;
            }

            var legacyBusiness = InMemoryAuthSessionStore.CreateDefaultLegacyBusiness(user.BusinessId > 0 ? user.BusinessId : 1);
            return new AuthSessionContext(user, legacyBusiness, user.DefaultBranchId ?? 1);
        }

        if (!_loggedOutInCircuit && _sessionStore != null &&
            _httpContextAccessor?.HttpContext?.Request.Cookies.TryGetValue(
                AuthEndpoints.SessionCookieName, out var rawToken) == true &&
            !string.IsNullOrWhiteSpace(rawToken))
        {
            var hydrated = _sessionStore.HydrateSessionContextFromRawToken(rawToken, out var sessionId);
            if (hydrated?.User != null && hydrated.User.Id > 0 && hydrated.User.IsActive)
            {
                _currentSessionId = sessionId;
                _currentUserId = hydrated.User.Id;
                _loginUsername = hydrated.User.Username;
                _loginPasswordHash = hydrated.User.PasswordHash;
                if (_sessionStore is PostgresAuthSessionStore)
                {
                    _cachedContext = hydrated;
                    _cachedContextAtUtc = _confirmedAtUtc = DateTime.UtcNow;
                }
                return hydrated;
            }
        }

        return null;
    }

    public bool Login(string username, string password)
        => Login(null, username, password);

    public bool Login(string? businessSlug, string username, string password)
    {
        if (_sessionStore != null)
        {
            var issued = _sessionStore.Authenticate(businessSlug, username, password);
            if (issued == null)
            {
                return false;
            }

            _cachedContext = null;
            _currentSessionId = issued.SessionId;
            _currentUserId = issued.User.Id;
            _loginUsername = issued.User.Username;
            _loginPasswordHash = issued.User.PasswordHash;
            _loggedOutInCircuit = false;
            OnAuthStateChanged?.Invoke();
            return true;
        }

        if (!string.IsNullOrWhiteSpace(businessSlug) &&
            !businessSlug.Trim().Equals(TenantService.DefaultBusinessSlug, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var user = FindLegacyUserByUsername(username);
        if (user == null || user.Id <= 0 || !user.IsActive || string.IsNullOrWhiteSpace(user.Username))
            return false;

        if (!BCrypt.Net.BCrypt.Verify(password, user.PasswordHash))
            return false;

        _currentSessionId = null;
        _currentUserId = user.Id;
        _loginUsername = user.Username;
        _loginPasswordHash = user.PasswordHash;
        _loggedOutInCircuit = false;
        OnAuthStateChanged?.Invoke();
        return true;
    }

    public bool AdoptSession(Guid sessionId, string username)
    {
        if (_sessionStore == null || sessionId == Guid.Empty || string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        var user = _sessionStore.ResolveSessionUser(sessionId);
        if (user == null || !user.IsActive ||
            !user.Username.Equals(username.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _cachedContext = null;
        _currentSessionId = sessionId;
        _currentUserId = user.Id;
        _loginUsername = user.Username;
        _loginPasswordHash = user.PasswordHash;
        _loggedOutInCircuit = false;
        OnAuthStateChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Fast operator switch inside an already authenticated circuit (primarily used for local/JSON fallback mode;
    /// cookie-backed PostgreSQL circuits rotate the HTTP session via POST /api/auth/pin-switch and call AdoptSession).
    /// </summary>
    public bool SwitchOperatorByPin(int targetUserId, string pin)
    {
        var currentBusinessId = CurrentBusinessId;
        if (!IsAuthenticated || !currentBusinessId.HasValue || targetUserId <= 0 ||
            !TenantUserService.TryNormalizePin(pin, out var normalizedPin))
        {
            return false;
        }

        var target = _userService != null
            ? _userService.GetById(targetUserId)
            : FindLegacyUserById(targetUserId);
        if (target == null || target.Id <= 0 || !target.IsActive ||
            target.BusinessId != currentBusinessId.Value ||
            string.IsNullOrWhiteSpace(target.Username) ||
            string.IsNullOrWhiteSpace(target.PinHash) ||
            !BCrypt.Net.BCrypt.Verify(normalizedPin, target.PinHash))
        {
            return false;
        }

        if (_currentSessionId.HasValue && _sessionStore != null)
        {
            _sessionStore.RevokeSession(_currentSessionId.Value, "Cambio rápido de operador (PIN)");
        }

        _cachedContext = null;
        _currentSessionId = null;
        _currentUserId = target.Id;
        _loginUsername = target.Username;
        _loginPasswordHash = target.PasswordHash;
        _loggedOutInCircuit = false;
        OnAuthStateChanged?.Invoke();
        return true;
    }

    /// <summary>Drops the briefly cached session context so the next read reflects the latest business/plan state.</summary>
    public void RefreshContext(bool notify = false)
    {
        _cachedContext = null;
        if (notify)
        {
            OnAuthStateChanged?.Invoke();
        }
    }

    public void Logout()
    {
        if (_currentSessionId.HasValue && _sessionStore != null)
        {
            _sessionStore.RevokeSession(_currentSessionId.Value, "Cierre de sesión");
        }

        _loggedOutInCircuit = true;
        ClearIdentity();
        OnAuthStateChanged?.Invoke();
    }

    private void ClearIdentity()
    {
        _cachedContext = null;
        _currentSessionId = null;
        _currentUserId = null;
        _loginUsername = null;
        _loginPasswordHash = null;
    }

    private User? FindLegacyUserById(int id)
        => _userService != null
            ? _userService.GetById(id)
            : _legacyStorage?.Users.FirstOrDefault(u => u.Id == id);

    private User? FindLegacyUserByUsername(string username)
        => _userService != null
            ? _userService.GetByUsername(username)
            : _legacyStorage?.Users.FirstOrDefault(u =>
                string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));

    public bool IsInRole(UserRole role)
    {
        return CurrentUser?.Role == role;
    }

    public bool HasPermission(Permission permission)
    {
        return CurrentUser is { } user && RolePermissions.HasPermission(user.Role, permission);
    }

    public void RequireAuth()
    {
        if (!IsAuthenticated)
            throw new UnauthorizedAccessException("Usuario no autenticado");
    }

    public void RequireRole(UserRole role)
    {
        RequireAuth();
        if (!IsInRole(role))
            throw new UnauthorizedAccessException($"Se requiere el rol {role}");
    }

    public void RequirePermission(Permission permission)
    {
        RequireAuth();
        if (!HasPermission(permission))
            throw new UnauthorizedAccessException($"Se requiere el permiso {permission}");
    }
}
