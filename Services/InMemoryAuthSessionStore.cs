using System.Collections.Concurrent;
using GastroApp.Models;
using Microsoft.Extensions.DependencyInjection;

namespace GastroApp.Services;

/// <summary>Transitional in-memory session store for JSON persistence mode when PostgreSQL is not configured.</summary>
public class InMemoryAuthSessionStore : IAuthSessionStore
{
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromDays(7);

    private readonly UserService? _userService;
    private readonly DataStorageService? _legacyStorage;
    private readonly ConcurrentDictionary<Guid, UserSession> _sessions = new();
    private readonly ConcurrentDictionary<string, Guid> _tokenIndex = new(StringComparer.Ordinal);
    private readonly object _switchLock = new();

    public InMemoryAuthSessionStore(UserService userService)
    {
        _userService = userService;
    }

    [ActivatorUtilitiesConstructor]
    public InMemoryAuthSessionStore(DataStorageService legacyStorage)
    {
        _legacyStorage = legacyStorage;
    }

    public Task<AuthSessionIssueResult?> AuthenticateAsync(
        string? businessSlug,
        string username,
        string password,
        string? deviceLabel = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(Authenticate(businessSlug, username, password, deviceLabel));

    public AuthSessionIssueResult? Authenticate(
        string? businessSlug,
        string username,
        string password,
        string? deviceLabel = null)
    {
        if (!string.IsNullOrWhiteSpace(businessSlug) &&
            !businessSlug.Trim().Equals(TenantService.DefaultBusinessSlug, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var user = _userService != null
            ? _userService.GetByUsername(username)
            : _legacyStorage?.Users.FirstOrDefault(u => u.Username == username);
        if (user == null || user.Id <= 0 || !user.IsActive || string.IsNullOrWhiteSpace(user.Username))
        {
            return null;
        }

        if (!BCrypt.Net.BCrypt.Verify(password, user.PasswordHash))
        {
            return null;
        }

        return CreateSession(user, deviceLabel);
    }

    public Task<AuthSessionIssueResult?> IssueSessionForUserAsync(
        User user,
        string? deviceLabel = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(CreateSession(user, deviceLabel));

    private AuthSessionIssueResult? CreateSession(User? user, string? deviceLabel)
    {
        if (user == null || user.Id <= 0 || !user.IsActive || string.IsNullOrWhiteSpace(user.Username))
        {
            return null;
        }

        var now = DateTime.UtcNow;
        var rawToken = SessionTokenCodec.CreateToken();
        var tokenHash = SessionTokenCodec.HashToken(rawToken);
        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            BusinessId = user.BusinessId,
            BranchId = user.DefaultBranchId,
            UserId = user.Id,
            TokenHash = tokenHash,
            PasswordHashSnapshot = user.PasswordHash,
            DeviceLabel = (deviceLabel ?? string.Empty).Trim(),
            CreatedAtUtc = now,
            LastSeenAtUtc = now,
            ExpiresAtUtc = now.Add(DefaultSessionLifetime)
        };

        _sessions[session.Id] = session;
        _tokenIndex[tokenHash] = session.Id;
        return new AuthSessionIssueResult(user, session.Id, rawToken, session.ExpiresAtUtc);
    }

    public User? HydrateFromRawToken(string rawToken, out Guid sessionId)
        => HydrateSessionContextFromRawToken(rawToken, out sessionId)?.User;

    public AuthSessionContext? HydrateSessionContextFromRawToken(string rawToken, out Guid sessionId)
    {
        sessionId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return null;
        }

        var tokenHash = SessionTokenCodec.HashToken(rawToken);
        if (!_tokenIndex.TryGetValue(tokenHash, out var id))
        {
            return null;
        }

        var context = ResolveSessionContext(id);
        if (context == null)
        {
            return null;
        }

        sessionId = id;
        return context;
    }

    public User? ResolveSessionUser(Guid sessionId)
        => ResolveSessionContext(sessionId)?.User;

    public AuthSessionContext? ResolveSessionContext(Guid sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return null;
        }

        if (!session.IsValidAt(DateTime.UtcNow))
        {
            return null;
        }

        var live = _userService != null
            ? _userService.GetById(session.UserId)
            : _legacyStorage?.Users.FirstOrDefault(u => u.Id == session.UserId);
        if (live == null || live.Id <= 0 || !live.IsActive || string.IsNullOrWhiteSpace(live.Username) ||
            live.PasswordHash != session.PasswordHashSnapshot)
        {
            return null;
        }

        var business = CreateDefaultLegacyBusiness(live.BusinessId > 0 ? live.BusinessId : 1);
        var branchId = session.BranchId ?? live.DefaultBranchId ?? 1;
        return new AuthSessionContext(live, business, branchId);
    }

    internal static Business CreateDefaultLegacyBusiness(int businessId = 1) => new()
    {
        Id = businessId,
        Slug = TenantService.DefaultBusinessSlug,
        Name = TenantService.DefaultBusinessName,
        PlanTier = PlanTier.Salon,
        SubscriptionStatus = SubscriptionStatus.Active,
        IsActive = true
    };

    public void RevokeSession(Guid sessionId, string reason)
    {
        if (_sessions.TryGetValue(sessionId, out var session) && !session.RevokedAtUtc.HasValue)
        {
            session.RevokedAtUtc = DateTime.UtcNow;
            session.RevokedReason = reason;
        }
    }

    public Task RevokeSessionAsync(Guid sessionId, string reason, CancellationToken cancellationToken = default)
    {
        RevokeSession(sessionId, reason);
        return Task.CompletedTask;
    }

    public void RevokeByRawToken(string rawToken, string reason)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return;
        }

        var tokenHash = SessionTokenCodec.HashToken(rawToken);
        if (_tokenIndex.TryGetValue(tokenHash, out var sessionId))
        {
            RevokeSession(sessionId, reason);
        }
    }

    public Task RevokeByRawTokenAsync(string rawToken, string reason, CancellationToken cancellationToken = default)
    {
        RevokeByRawToken(rawToken, reason);
        return Task.CompletedTask;
    }

    public Task<AuthSessionIssueResult?> SwitchOperatorByPinAsync(
        string currentSessionToken,
        int targetUserId,
        string pin,
        string? userAgent = null,
        string? ipAddress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(currentSessionToken) || targetUserId <= 0 ||
            !TenantUserService.TryNormalizePin(pin, out var normalizedPin))
        {
            return Task.FromResult<AuthSessionIssueResult?>(null);
        }

        lock (_switchLock)
        {
            var currentContext = HydrateSessionContextFromRawToken(currentSessionToken, out var oldSessionId);
            if (currentContext?.User == null || oldSessionId == Guid.Empty)
            {
                return Task.FromResult<AuthSessionIssueResult?>(null);
            }

            var targetUser = _userService != null
                ? _userService.GetById(targetUserId)
                : _legacyStorage?.Users.FirstOrDefault(u => u.Id == targetUserId);
            if (targetUser == null || !targetUser.IsActive ||
                targetUser.BusinessId != currentContext.User.BusinessId ||
                string.IsNullOrWhiteSpace(targetUser.PinHash) ||
                !BCrypt.Net.BCrypt.Verify(normalizedPin, targetUser.PinHash))
            {
                return Task.FromResult<AuthSessionIssueResult?>(null);
            }

            RevokeSession(oldSessionId, "Cambio rápido de operador (PIN)");

            var now = DateTime.UtcNow;
            var rawToken = SessionTokenCodec.CreateToken();
            var tokenHash = SessionTokenCodec.HashToken(rawToken);
            var nextSession = new UserSession
            {
                Id = Guid.NewGuid(),
                BusinessId = targetUser.BusinessId,
                BranchId = targetUser.DefaultBranchId ?? currentContext.BranchId,
                UserId = targetUser.Id,
                TokenHash = tokenHash,
                PasswordHashSnapshot = targetUser.PasswordHash,
                DeviceLabel = (userAgent ?? string.Empty).Trim(),
                CreatedAtUtc = now,
                LastSeenAtUtc = now,
                ExpiresAtUtc = now.Add(DefaultSessionLifetime)
            };

            _sessions[nextSession.Id] = nextSession;
            _tokenIndex[tokenHash] = nextSession.Id;
            return Task.FromResult<AuthSessionIssueResult?>(
                new AuthSessionIssueResult(targetUser, nextSession.Id, rawToken, nextSession.ExpiresAtUtc));
        }
    }
}
