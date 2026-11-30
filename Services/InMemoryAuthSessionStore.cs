using System.Collections.Concurrent;
using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Transitional in-memory session store for JSON persistence mode when PostgreSQL is not configured.</summary>
public class InMemoryAuthSessionStore : IAuthSessionStore
{
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromDays(7);

    private readonly UserService _userService;
    private readonly ConcurrentDictionary<Guid, UserSession> _sessions = new();
    private readonly ConcurrentDictionary<string, Guid> _tokenIndex = new(StringComparer.Ordinal);

    public InMemoryAuthSessionStore(UserService userService)
    {
        _userService = userService;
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

        var user = _userService.GetByUsername(username);
        if (user == null || user.Id <= 0 || !user.IsActive || string.IsNullOrWhiteSpace(user.Username))
        {
            return null;
        }

        if (!BCrypt.Net.BCrypt.Verify(password, user.PasswordHash))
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

        var user = ResolveSessionUser(id);
        if (user == null)
        {
            return null;
        }

        sessionId = id;
        return user;
    }

    public User? ResolveSessionUser(Guid sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return null;
        }

        if (!session.IsValidAt(DateTime.UtcNow))
        {
            return null;
        }

        var live = _userService.GetById(session.UserId);
        if (live == null || live.Id <= 0 || !live.IsActive || string.IsNullOrWhiteSpace(live.Username) ||
            live.PasswordHash != session.PasswordHashSnapshot)
        {
            return null;
        }

        return live;
    }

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
}
