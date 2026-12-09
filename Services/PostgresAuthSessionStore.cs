using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>PostgreSQL-backed session store for multi-device, reload-surviving, revocable authentication.</summary>
public class PostgresAuthSessionStore : IAuthSessionStore
{
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromDays(30);

    private readonly IDbContextFactory<GastroDbContext> _dbFactory;
    private readonly TenantUserService _tenantUserService;

    public PostgresAuthSessionStore(IDbContextFactory<GastroDbContext> dbFactory, TenantUserService tenantUserService)
    {
        _dbFactory = dbFactory;
        _tenantUserService = tenantUserService;
    }

    public async Task<AuthSessionIssueResult?> AuthenticateAsync(
        string? businessSlug,
        string username,
        string password,
        string? deviceLabel = null,
        CancellationToken cancellationToken = default)
    {
        var user = await _tenantUserService.AuthenticateAsync(businessSlug, username, password, cancellationToken).ConfigureAwait(false);
        if (user == null)
        {
            return null;
        }

        return await IssueSessionForUserAsync(user, deviceLabel, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AuthSessionIssueResult?> IssueSessionForUserAsync(
        User user,
        string? deviceLabel = null,
        CancellationToken cancellationToken = default)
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
            DeviceLabel = NormalizeDeviceLabel(deviceLabel),
            CreatedAtUtc = now,
            LastSeenAtUtc = now,
            ExpiresAtUtc = now.Add(DefaultSessionLifetime)
        };

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        db.UserSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return new AuthSessionIssueResult(user, session.Id, rawToken, session.ExpiresAtUtc);
    }

    public AuthSessionIssueResult? Authenticate(
        string? businessSlug,
        string username,
        string password,
        string? deviceLabel = null)
        => Task.Run(() => AuthenticateAsync(businessSlug, username, password, deviceLabel)).GetAwaiter().GetResult();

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
        var utcNow = DateTime.UtcNow;

        using var db = _dbFactory.CreateDbContext();
        var session = db.UserSessions
            .AsNoTracking()
            .Include(s => s.User)
            .Include(s => s.Business)
            .FirstOrDefault(s => s.TokenHash == tokenHash);

        if (!IsSessionAndUserValid(session, utcNow))
        {
            return null;
        }

        sessionId = session!.Id;
        var branchId = ResolveBranchId(db, session);
        return new AuthSessionContext(session.User!, session.Business, branchId);
    }

    public User? ResolveSessionUser(Guid sessionId)
        => ResolveSessionContext(sessionId)?.User;

    public AuthSessionContext? ResolveSessionContext(Guid sessionId)
    {
        if (sessionId == Guid.Empty)
        {
            return null;
        }

        var utcNow = DateTime.UtcNow;
        using var db = _dbFactory.CreateDbContext();
        var session = db.UserSessions
            .AsNoTracking()
            .Include(s => s.User)
            .Include(s => s.Business)
            .FirstOrDefault(s => s.Id == sessionId);

        if (!IsSessionAndUserValid(session, utcNow))
        {
            return null;
        }

        var branchId = ResolveBranchId(db, session!);
        return new AuthSessionContext(session!.User!, session.Business, branchId);
    }

    private static int? ResolveBranchId(GastroDbContext db, UserSession session)
    {
        if (session.BranchId.HasValue && session.BranchId.Value > 0)
        {
            return session.BranchId.Value;
        }

        if (session.User?.DefaultBranchId is > 0)
        {
            return session.User.DefaultBranchId.Value;
        }

        return db.Branches
            .AsNoTracking()
            .Where(b => b.BusinessId == session.BusinessId && b.IsActive)
            .OrderByDescending(b => b.IsMain)
            .ThenBy(b => b.Id)
            .Select(b => (int?)b.Id)
            .FirstOrDefault();
    }

    public void RevokeSession(Guid sessionId, string reason)
    {
        if (sessionId == Guid.Empty)
        {
            return;
        }

        using var db = _dbFactory.CreateDbContext();
        var session = db.UserSessions.FirstOrDefault(s => s.Id == sessionId);
        if (session == null || session.RevokedAtUtc.HasValue)
        {
            return;
        }

        session.RevokedAtUtc = DateTime.UtcNow;
        session.RevokedReason = NormalizeReason(reason);
        db.SaveChanges();
    }

    public async Task RevokeSessionAsync(Guid sessionId, string reason, CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
        {
            return;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var session = await db.UserSessions.FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
        if (session == null || session.RevokedAtUtc.HasValue)
        {
            return;
        }

        session.RevokedAtUtc = DateTime.UtcNow;
        session.RevokedReason = NormalizeReason(reason);
        await db.SaveChangesAsync(cancellationToken);
    }

    public void RevokeByRawToken(string rawToken, string reason)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return;
        }

        var tokenHash = SessionTokenCodec.HashToken(rawToken);
        using var db = _dbFactory.CreateDbContext();
        var session = db.UserSessions.FirstOrDefault(s => s.TokenHash == tokenHash);
        if (session == null || session.RevokedAtUtc.HasValue)
        {
            return;
        }

        session.RevokedAtUtc = DateTime.UtcNow;
        session.RevokedReason = NormalizeReason(reason);
        db.SaveChanges();
    }

    public async Task RevokeByRawTokenAsync(string rawToken, string reason, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return;
        }

        var tokenHash = SessionTokenCodec.HashToken(rawToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var session = await db.UserSessions.FirstOrDefaultAsync(s => s.TokenHash == tokenHash, cancellationToken);
        if (session == null || session.RevokedAtUtc.HasValue)
        {
            return;
        }

        session.RevokedAtUtc = DateTime.UtcNow;
        session.RevokedReason = NormalizeReason(reason);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<AuthSessionIssueResult?> SwitchOperatorByPinAsync(
        string currentSessionToken,
        int targetUserId,
        string pin,
        string? userAgent = null,
        string? ipAddress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(currentSessionToken) || targetUserId <= 0)
        {
            return null;
        }

        var utcNow = DateTime.UtcNow;
        var currentHash = SessionTokenCodec.HashToken(currentSessionToken);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var currentSession = await db.UserSessions
            .Include(s => s.User)
            .Include(s => s.Business)
            .FirstOrDefaultAsync(s => s.TokenHash == currentHash, cancellationToken)
            .ConfigureAwait(false);

        if (!IsSessionAndUserValid(currentSession, utcNow))
        {
            return null;
        }

        var targetUser = await _tenantUserService
            .AuthenticateByPinAsync(currentSession!.BusinessId, targetUserId, pin, cancellationToken)
            .ConfigureAwait(false);
        if (targetUser == null || targetUser.BusinessId != currentSession.BusinessId)
        {
            return null;
        }

        currentSession.RevokedAtUtc = utcNow;
        currentSession.RevokedReason = NormalizeReason("Cambio rápido de operador (PIN)");

        var rawToken = SessionTokenCodec.CreateToken();
        var nextSession = new UserSession
        {
            Id = Guid.NewGuid(),
            BusinessId = currentSession.BusinessId,
            BranchId = targetUser.DefaultBranchId ?? currentSession.BranchId,
            UserId = targetUser.Id,
            TokenHash = SessionTokenCodec.HashToken(rawToken),
            PasswordHashSnapshot = targetUser.PasswordHash,
            DeviceLabel = NormalizeDeviceLabel(userAgent),
            CreatedAtUtc = utcNow,
            LastSeenAtUtc = utcNow,
            ExpiresAtUtc = utcNow.Add(DefaultSessionLifetime)
        };

        db.UserSessions.Add(nextSession);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new AuthSessionIssueResult(targetUser, nextSession.Id, rawToken, nextSession.ExpiresAtUtc);
    }

    private static bool IsSessionAndUserValid(UserSession? session, DateTime utcNow)
    {
        if (session == null || !session.IsValidAt(utcNow))
        {
            return false;
        }

        if (session.Business == null || !session.Business.IsActive)
        {
            return false;
        }

        var user = session.User;
        if (user == null || user.Id <= 0 || !user.IsActive || string.IsNullOrWhiteSpace(user.Username))
        {
            return false;
        }

        return user.PasswordHash == session.PasswordHashSnapshot;
    }

    private static string NormalizeDeviceLabel(string? deviceLabel)
    {
        var trimmed = (deviceLabel ?? string.Empty).Trim();
        return trimmed.Length > 120 ? trimmed[..120] : trimmed;
    }

    private static string NormalizeReason(string? reason)
    {
        var trimmed = string.IsNullOrWhiteSpace(reason) ? "Sesión revocada" : reason.Trim();
        return trimmed.Length > 160 ? trimmed[..160] : trimmed;
    }
}
