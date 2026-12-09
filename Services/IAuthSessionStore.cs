using GastroApp.Models;

namespace GastroApp.Services;

public sealed record AuthSessionIssueResult(User User, Guid SessionId, string RawToken, DateTime ExpiresAtUtc);

public sealed record AuthSessionContext(User User, Business? Business, int? BranchId);

/// <summary>Persistence-backed store for revocable opaque authentication sessions.</summary>
public interface IAuthSessionStore
{
    Task<AuthSessionIssueResult?> AuthenticateAsync(
        string? businessSlug,
        string username,
        string password,
        string? deviceLabel = null,
        CancellationToken cancellationToken = default);

    AuthSessionIssueResult? Authenticate(
        string? businessSlug,
        string username,
        string password,
        string? deviceLabel = null);

    Task<AuthSessionIssueResult?> IssueSessionForUserAsync(
        User user,
        string? deviceLabel = null,
        CancellationToken cancellationToken = default);

    User? HydrateFromRawToken(string rawToken, out Guid sessionId);

    AuthSessionContext? HydrateSessionContextFromRawToken(string rawToken, out Guid sessionId);

    User? ResolveSessionUser(Guid sessionId);

    AuthSessionContext? ResolveSessionContext(Guid sessionId);

    void RevokeSession(Guid sessionId, string reason);

    Task RevokeSessionAsync(Guid sessionId, string reason, CancellationToken cancellationToken = default);

    void RevokeByRawToken(string rawToken, string reason);

    Task RevokeByRawTokenAsync(string rawToken, string reason, CancellationToken cancellationToken = default);

    Task<AuthSessionIssueResult?> SwitchOperatorByPinAsync(
        string currentSessionToken,
        int targetUserId,
        string pin,
        string? userAgent = null,
        string? ipAddress = null,
        CancellationToken cancellationToken = default);
}
