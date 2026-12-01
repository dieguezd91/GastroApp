using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Manages tenant-scoped users, operational roles, and session revocation in PostgreSQL.</summary>
public class TenantUserService
{
    public const int DefaultPasswordMinLength = 6;

    // Constant-work BCrypt hash used when a business or user is not found so timing does not leak username existence.
    private static readonly string DummyPasswordHash = BCrypt.Net.BCrypt.HashPassword("gastroapp-timing-guard-placeholder");

    private readonly IDbContextFactory<GastroDbContext> _dbFactory;
    private readonly TenantWorkspaceRegistry? _workspaceRegistry;

    public TenantUserService(
        IDbContextFactory<GastroDbContext> dbFactory,
        TenantWorkspaceRegistry? workspaceRegistry = null)
    {
        _dbFactory = dbFactory;
        _workspaceRegistry = workspaceRegistry;
    }

    public async Task<User> EnsureDefaultOwnerAsync(int businessId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.Users
            .AsNoTracking()
            .Where(u => u.BusinessId == businessId)
            .OrderBy(u => u.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (existing != null)
        {
            return existing;
        }

        var mainBranchId = await db.Branches
            .AsNoTracking()
            .Where(b => b.BusinessId == businessId)
            .OrderByDescending(b => b.IsMain)
            .ThenBy(b => b.Id)
            .Select(b => (int?)b.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var owner = new User
        {
            BusinessId = businessId,
            DefaultBranchId = mainBranchId,
            Username = "admin",
            NormalizedUsername = "admin",
            DisplayName = "Administrador",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("admin"),
            Role = UserRole.Owner,
            IsActive = true
        };

        db.Users.Add(owner);
        await db.SaveChangesAsync(cancellationToken);
        _workspaceRegistry?.AdvanceGlobalId("Users", owner.Id);
        _workspaceRegistry?.RefreshTenantUsers(businessId);
        return owner;
    }

    public async Task<IReadOnlyList<User>> GetUsersAsync(int businessId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Users
            .AsNoTracking()
            .Where(u => u.BusinessId == businessId)
            .OrderBy(u => u.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<User> CreateUserAsync(
        int businessId,
        string username,
        string password,
        UserRole role,
        string? displayName = null,
        int? defaultBranchId = null,
        string? pin = null,
        User? actor = null,
        CancellationToken cancellationToken = default)
    {
        if (actor != null)
        {
            EnsureCanManageTeam(actor, businessId, role);
        }

        var normalizedUsername = NormalizeAndValidateUsername(username);
        ValidatePassword(password);
        if (!Enum.IsDefined(role))
        {
            throw new InvalidOperationException("Elegí un rol válido.");
        }

        var pinHash = NormalizeAndHashOptionalPin(pin);
        var trimmedDisplayName = (displayName ?? string.Empty).Trim();
        if (trimmedDisplayName.Length > 120)
        {
            trimmedDisplayName = trimmedDisplayName[..120];
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var businessExists = await db.Businesses
            .AsNoTracking()
            .AnyAsync(b => b.Id == businessId, cancellationToken);
        if (!businessExists)
        {
            throw new InvalidOperationException("El negocio no existe.");
        }

        if (defaultBranchId.HasValue)
        {
            var validBranch = await db.Branches
                .AsNoTracking()
                .AnyAsync(b => b.Id == defaultBranchId.Value && b.BusinessId == businessId, cancellationToken);
            if (!validBranch)
            {
                throw new InvalidOperationException("La sucursal seleccionada no pertenece a este negocio.");
            }
        }

        var lower = normalizedUsername.ToLowerInvariant();
        var duplicate = await db.Users
            .AsNoTracking()
            .AnyAsync(u => u.BusinessId == businessId && u.NormalizedUsername == lower, cancellationToken);
        if (duplicate)
        {
            throw new InvalidOperationException("Ya existe un usuario con ese nombre en este negocio.");
        }

        var user = new User
        {
            BusinessId = businessId,
            DefaultBranchId = defaultBranchId,
            Username = normalizedUsername,
            NormalizedUsername = lower,
            DisplayName = trimmedDisplayName,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(password),
            PinHash = pinHash,
            Role = role,
            IsActive = true
        };

        db.Users.Add(user);
        await db.SaveChangesAsync(cancellationToken);
        _workspaceRegistry?.AdvanceGlobalId("Users", user.Id);
        _workspaceRegistry?.RefreshTenantUsers(businessId);
        return user;
    }

    public async Task<User?> AuthenticateAsync(
        string? businessSlug,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        var normalizedUsername = username.Trim().ToLowerInvariant();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        User? user;
        if (string.IsNullOrWhiteSpace(businessSlug))
        {
            // If the user left the optional business slug blank, auto-resolve when the username is unique
            // across active businesses; otherwise fall back to the default business ("principal").
            var candidates = await db.Users
                .AsNoTracking()
                .Where(u => u.NormalizedUsername == normalizedUsername && u.IsActive && u.Business!.IsActive)
                .OrderBy(u => u.Id)
                .Take(2)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (candidates.Count == 1)
            {
                user = candidates[0];
            }
            else
            {
                var defaultBusiness = await db.Businesses
                    .AsNoTracking()
                    .FirstOrDefaultAsync(b => b.Slug == TenantService.DefaultBusinessSlug && b.IsActive, cancellationToken)
                    .ConfigureAwait(false);
                if (defaultBusiness == null)
                {
                    _ = BCrypt.Net.BCrypt.Verify(password, DummyPasswordHash);
                    return null;
                }

                user = await db.Users
                    .AsNoTracking()
                    .FirstOrDefaultAsync(u =>
                        u.BusinessId == defaultBusiness.Id &&
                        u.NormalizedUsername == normalizedUsername &&
                        u.IsActive,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            var normalizedSlug = businessSlug.Trim().ToLowerInvariant();
            var suggestedSlug = BusinessRules.SuggestSlug(businessSlug);
            var business = await db.Businesses
                .AsNoTracking()
                .FirstOrDefaultAsync(b =>
                    b.IsActive &&
                    (b.Slug == normalizedSlug || (!string.IsNullOrEmpty(suggestedSlug) && b.Slug == suggestedSlug)),
                    cancellationToken)
                .ConfigureAwait(false);
            if (business == null)
            {
                _ = BCrypt.Net.BCrypt.Verify(password, DummyPasswordHash);
                return null;
            }

            user = await db.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u =>
                    u.BusinessId == business.Id &&
                    u.NormalizedUsername == normalizedUsername &&
                    u.IsActive,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (user == null || string.IsNullOrWhiteSpace(user.PasswordHash))
        {
            _ = BCrypt.Net.BCrypt.Verify(password, DummyPasswordHash);
            return null;
        }

        return BCrypt.Net.BCrypt.Verify(password, user.PasswordHash) ? user : null;
    }

    public async Task SetUserActiveAsync(
        int businessId,
        int targetUserId,
        bool isActive,
        User? actor,
        string? revocationReason = null,
        CancellationToken cancellationToken = default)
    {
        var liveActor = EnsureActorCanManageTeam(actor, businessId);

        if (!isActive && liveActor.Id == targetUserId)
        {
            throw new InvalidOperationException("No podés desactivar tu propio usuario.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var target = await db.Users
            .FirstOrDefaultAsync(u => u.BusinessId == businessId && u.Id == targetUserId, cancellationToken)
            ?? throw new InvalidOperationException("El usuario no existe.");

        if (!RolePermissions.IsOwnerLevel(liveActor.Role) && RolePermissions.IsOwnerLevel(target.Role))
        {
            throw new UnauthorizedAccessException("Solo el dueño puede gestionar cuentas de dueño o administrador.");
        }

        if (!isActive && RolePermissions.IsOwnerLevel(target.Role))
        {
            var activeOwnersCount = await db.Users
                .CountAsync(u => u.BusinessId == businessId && u.IsActive &&
                                 (u.Role == UserRole.Owner || u.Role == UserRole.Admin), cancellationToken);
            if (activeOwnersCount <= 1)
            {
                throw new InvalidOperationException("El negocio debe conservar al menos un dueño activo.");
            }
        }

        target.IsActive = isActive;

        if (!isActive)
        {
            var now = DateTime.UtcNow;
            var reason = string.IsNullOrWhiteSpace(revocationReason) ? "Usuario desactivado" : revocationReason.Trim();
            var sessions = await db.UserSessions
                .Where(s => s.BusinessId == businessId && s.UserId == targetUserId && s.RevokedAtUtc == null)
                .ToListAsync(cancellationToken);

            foreach (var session in sessions)
            {
                session.RevokedAtUtc = now;
                session.RevokedReason = reason;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        _workspaceRegistry?.RefreshTenantUsers(businessId);
    }

    public async Task ChangeRoleAsync(
        int businessId,
        int targetUserId,
        UserRole newRole,
        User? actor,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(newRole))
        {
            throw new InvalidOperationException("Elegí un rol válido.");
        }

        var liveActor = EnsureActorCanManageTeam(actor, businessId);
        if (!RolePermissions.IsOwnerLevel(liveActor.Role) && RolePermissions.IsOwnerLevel(newRole))
        {
            throw new UnauthorizedAccessException("Solo el dueño puede gestionar cuentas de dueño o administrador.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var target = await db.Users
            .FirstOrDefaultAsync(u => u.BusinessId == businessId && u.Id == targetUserId, cancellationToken)
            ?? throw new InvalidOperationException("El usuario no existe.");

        if (!RolePermissions.IsOwnerLevel(liveActor.Role) && RolePermissions.IsOwnerLevel(target.Role))
        {
            throw new UnauthorizedAccessException("Solo el dueño puede gestionar cuentas de dueño o administrador.");
        }

        if (target.IsActive && RolePermissions.IsOwnerLevel(target.Role) && !RolePermissions.IsOwnerLevel(newRole))
        {
            var activeOwnersCount = await db.Users
                .CountAsync(u => u.BusinessId == businessId && u.IsActive &&
                                 (u.Role == UserRole.Owner || u.Role == UserRole.Admin), cancellationToken);
            if (activeOwnersCount <= 1)
            {
                throw new InvalidOperationException("El negocio debe conservar al menos un dueño activo.");
            }
        }

        target.Role = newRole;
        await db.SaveChangesAsync(cancellationToken);
        _workspaceRegistry?.RefreshTenantUsers(businessId);
    }

    public async Task ResetPasswordAsync(
        int businessId,
        int targetUserId,
        string newPassword,
        User? actor,
        CancellationToken cancellationToken = default)
    {
        var liveActor = EnsureActorCanManageTeam(actor, businessId);
        ValidatePassword(newPassword);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var target = await db.Users
            .FirstOrDefaultAsync(u => u.BusinessId == businessId && u.Id == targetUserId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("El usuario no existe.");

        if (!RolePermissions.IsOwnerLevel(liveActor.Role) && RolePermissions.IsOwnerLevel(target.Role))
        {
            throw new UnauthorizedAccessException("Solo el dueño puede gestionar cuentas de dueño o administrador.");
        }

        target.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);

        var now = DateTime.UtcNow;
        var sessions = await db.UserSessions
            .Where(s => s.BusinessId == businessId && s.UserId == targetUserId && s.RevokedAtUtc == null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var session in sessions)
        {
            session.RevokedAtUtc = now;
            session.RevokedReason = "Contraseña restablecida";
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        _workspaceRegistry?.RefreshTenantUsers(businessId);
    }

    public async Task SetPinAsync(
        int businessId,
        int targetUserId,
        string? pin,
        User? actor,
        CancellationToken cancellationToken = default)
    {
        var liveActor = EnsureActorCanManageTeam(actor, businessId);
        var pinHash = NormalizeAndHashOptionalPin(pin);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var target = await db.Users
            .FirstOrDefaultAsync(u => u.BusinessId == businessId && u.Id == targetUserId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("El usuario no existe.");

        if (!RolePermissions.IsOwnerLevel(liveActor.Role) && RolePermissions.IsOwnerLevel(target.Role))
        {
            throw new UnauthorizedAccessException("Solo el dueño puede gestionar cuentas de dueño o administrador.");
        }

        target.PinHash = pinHash;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _workspaceRegistry?.RefreshTenantUsers(businessId);
    }

    public async Task<IReadOnlyList<UserSession>> GetActiveSessionsAsync(
        int businessId,
        int? userId = null,
        CancellationToken cancellationToken = default)
    {
        var utcNow = DateTime.UtcNow;
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.UserSessions
            .AsNoTracking()
            .Where(s => s.BusinessId == businessId && s.RevokedAtUtc == null && s.ExpiresAtUtc > utcNow);

        if (userId.HasValue)
        {
            query = query.Where(s => s.UserId == userId.Value);
        }

        return await query
            .OrderByDescending(s => s.LastSeenAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task RevokeSessionAsync(
        int businessId,
        Guid sessionId,
        User? actor,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var liveActor = EnsureActorCanManageTeam(actor, businessId);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var session = await db.UserSessions
            .Include(s => s.User)
            .FirstOrDefaultAsync(s => s.BusinessId == businessId && s.Id == sessionId, cancellationToken);
        if (session == null)
        {
            return;
        }

        if (session.User != null && !RolePermissions.IsOwnerLevel(liveActor.Role) && RolePermissions.IsOwnerLevel(session.User.Role))
        {
            throw new UnauthorizedAccessException("Solo el dueño puede gestionar cuentas de dueño o administrador.");
        }

        if (!session.RevokedAtUtc.HasValue)
        {
            session.RevokedAtUtc = DateTime.UtcNow;
            session.RevokedReason = string.IsNullOrWhiteSpace(reason) ? "Sesión revocada" : reason.Trim();
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task RevokeUserSessionsAsync(
        int businessId,
        int targetUserId,
        User? actor,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var liveActor = EnsureActorCanManageTeam(actor, businessId);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var target = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.BusinessId == businessId && u.Id == targetUserId, cancellationToken);
        if (target != null && !RolePermissions.IsOwnerLevel(liveActor.Role) && RolePermissions.IsOwnerLevel(target.Role))
        {
            throw new UnauthorizedAccessException("Solo el dueño puede gestionar cuentas de dueño o administrador.");
        }

        var now = DateTime.UtcNow;
        var resolvedReason = string.IsNullOrWhiteSpace(reason) ? "Sesiones revocadas" : reason.Trim();
        var sessions = await db.UserSessions
            .Where(s => s.BusinessId == businessId && s.UserId == targetUserId && s.RevokedAtUtc == null)
            .ToListAsync(cancellationToken);

        foreach (var session in sessions)
        {
            session.RevokedAtUtc = now;
            session.RevokedReason = resolvedReason;
        }

        if (sessions.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private static User EnsureActorCanManageTeam(User? actor, int businessId)
    {
        if (actor == null || !actor.IsActive || actor.BusinessId != businessId ||
            !RolePermissions.HasPermission(actor.Role, Permission.ManageTeam))
        {
            throw new UnauthorizedAccessException("No tenés permisos para gestionar el equipo.");
        }

        return actor;
    }

    private static void EnsureCanManageTeam(User actor, int businessId, UserRole targetRole)
    {
        var liveActor = EnsureActorCanManageTeam(actor, businessId);
        if (!RolePermissions.IsOwnerLevel(liveActor.Role) && RolePermissions.IsOwnerLevel(targetRole))
        {
            throw new UnauthorizedAccessException("Solo el dueño puede gestionar cuentas de dueño o administrador.");
        }
    }

    internal static string NormalizeAndValidateUsername(string username)
    {
        var trimmed = (username ?? string.Empty).Trim();
        if (trimmed.Length < 2 || trimmed.Length > 64 || trimmed.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException("Ingresá un nombre de usuario válido (2 a 64 caracteres, sin espacios).");
        }

        return trimmed;
    }

    internal static void ValidatePassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < DefaultPasswordMinLength)
        {
            throw new InvalidOperationException("La contraseña debe tener al menos 6 caracteres.");
        }
    }

    private static string? NormalizeAndHashOptionalPin(string? pin)
    {
        if (string.IsNullOrWhiteSpace(pin))
        {
            return null;
        }

        if (!TryNormalizePin(pin, out var normalized))
        {
            throw new InvalidOperationException("El PIN debe tener entre 4 y 6 dígitos numéricos.");
        }

        return BCrypt.Net.BCrypt.HashPassword(normalized);
    }

    internal static bool TryNormalizePin(string? pin, out string normalizedPin)
    {
        normalizedPin = string.Empty;
        if (string.IsNullOrWhiteSpace(pin))
        {
            return false;
        }

        var trimmed = pin.Trim();
        if (trimmed.Length < 4 || trimmed.Length > 6 || !trimmed.All(char.IsAsciiDigit))
        {
            return false;
        }

        normalizedPin = trimmed;
        return true;
    }

    public async Task<IReadOnlyList<PinOperatorInfo>> GetPinOperatorsAsync(
        int businessId,
        CancellationToken cancellationToken = default)
    {
        if (businessId <= 0)
        {
            return [];
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Users
            .AsNoTracking()
            .Where(u =>
                u.BusinessId == businessId &&
                u.IsActive &&
                u.Business != null &&
                u.Business.IsActive &&
                !string.IsNullOrEmpty(u.PinHash))
            .OrderBy(u => u.Username)
            .Select(u => new PinOperatorInfo(u.Id, u.Username, u.Role))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<User?> AuthenticateByPinAsync(
        int businessId,
        int userId,
        string pin,
        CancellationToken cancellationToken = default)
    {
        if (businessId <= 0 || userId <= 0 || !TryNormalizePin(pin, out var normalizedPin))
        {
            _ = BCrypt.Net.BCrypt.Verify("0000", DummyPasswordHash);
            return null;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var user = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u =>
                u.Id == userId &&
                u.BusinessId == businessId &&
                u.IsActive &&
                u.Business != null &&
                u.Business.IsActive,
                cancellationToken)
            .ConfigureAwait(false);

        if (user == null || string.IsNullOrWhiteSpace(user.PinHash))
        {
            _ = BCrypt.Net.BCrypt.Verify(normalizedPin, DummyPasswordHash);
            return null;
        }

        return BCrypt.Net.BCrypt.Verify(normalizedPin, user.PinHash) ? user : null;
    }

    public async Task<User?> VerifySupervisorPinAsync(
        int businessId,
        string pin,
        int? supervisorUserId = null,
        CancellationToken cancellationToken = default)
    {
        if (businessId <= 0 || !TryNormalizePin(pin, out var normalizedPin))
        {
            _ = BCrypt.Net.BCrypt.Verify("0000", DummyPasswordHash);
            return null;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.Users
            .AsNoTracking()
            .Where(u =>
                u.BusinessId == businessId &&
                u.IsActive &&
                u.Business != null &&
                u.Business.IsActive &&
                !string.IsNullOrEmpty(u.PinHash));

        if (supervisorUserId.HasValue)
        {
            query = query.Where(u => u.Id == supervisorUserId.Value);
        }

        var candidates = await query
            .OrderBy(u => u.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var candidate in candidates)
        {
            if (!RolePermissions.HasPermission(candidate.Role, Permission.AuthorizeSupervisorAction) ||
                string.IsNullOrWhiteSpace(candidate.PinHash))
            {
                continue;
            }

            if (BCrypt.Net.BCrypt.Verify(normalizedPin, candidate.PinHash))
            {
                return candidate;
            }
        }

        _ = BCrypt.Net.BCrypt.Verify(normalizedPin, DummyPasswordHash);
        return null;
    }
}
