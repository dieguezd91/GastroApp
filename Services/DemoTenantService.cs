using System.Collections.Concurrent;
using System.Security.Cryptography;
using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

public enum DemoAccountRole
{
    Owner = 0,
    Employee = 1
}

public sealed record DemoResetResult(
    bool ResetPerformed,
    bool CooldownActive,
    int RetryAfterSeconds,
    DateTime? ResetAtUtc);

/// <summary>Singleton orchestrator that initializes, serves, and safely resets the isolated public demo tenant.</summary>
public class DemoTenantService
{
    private readonly IDbContextFactory<GastroDbContext> _dbFactory;
    private readonly DemoModeService _demoMode;
    private readonly PostgresWorkspaceBridge _bridge;
    private readonly TenantWorkspaceRegistry? _workspaceRegistry;
    private readonly ILogger<DemoTenantService> _logger;
    private readonly bool _isPostgresConfigured;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _resetTimeLock = new();
    private DateTime? _lastResetAtUtc;

    public DemoTenantService(
        IDbContextFactory<GastroDbContext> dbFactory,
        DemoModeService demoMode,
        PostgresWorkspaceBridge bridge,
        TenantWorkspaceRegistry? workspaceRegistry,
        ILogger<DemoTenantService> logger,
        bool isPostgresConfigured = true,
        Func<DateTime>? utcNowProvider = null)
    {
        _dbFactory = dbFactory;
        _demoMode = demoMode;
        _bridge = bridge;
        _workspaceRegistry = workspaceRegistry;
        _logger = logger;
        _isPostgresConfigured = isPostgresConfigured;
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    public DateTime? LastResetAtUtc
    {
        get { lock (_resetTimeLock) { return _lastResetAtUtc; } }
        private set { lock (_resetTimeLock) { _lastResetAtUtc = value; } }
    }

    public async Task EnsureDemoReadyAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfiguredAndSafe();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var (business, branch) = await EnsureBusinessAndBranchAsync(db, cancellationToken).ConfigureAwait(false);
            var baseUsers = await EnsureBaseUsersAsync(db, business.Id, branch.Id, cancellationToken).ConfigureAwait(false);

            var hasOperationalData =
                await db.Products.AsNoTracking().AnyAsync(p => p.BusinessId == business.Id, cancellationToken).ConfigureAwait(false) &&
                await db.Sales.AsNoTracking().AnyAsync(s => s.BusinessId == business.Id, cancellationToken).ConfigureAwait(false);

            if (!hasOperationalData)
            {
                ResetWorkspaceCore(business.Id, branch.Id, baseUsers);
                LastResetAtUtc = _utcNow();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DemoResetResult> ResetDemoAsync(
        bool enforceCooldown = false,
        CancellationToken cancellationToken = default)
    {
        EnsureConfiguredAndSafe();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _utcNow();
            var cooldownSeconds = Math.Max(0, _demoMode.Options.ManualResetCooldownSeconds);
            if (enforceCooldown && cooldownSeconds > 0 && LastResetAtUtc is { } lastReset)
            {
                var elapsed = now - lastReset;
                var remaining = TimeSpan.FromSeconds(cooldownSeconds) - elapsed;
                if (remaining > TimeSpan.Zero)
                {
                    return new DemoResetResult(
                        ResetPerformed: false,
                        CooldownActive: true,
                        RetryAfterSeconds: Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds)),
                        ResetAtUtc: lastReset);
                }
            }

            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var (business, branch) = await EnsureBusinessAndBranchAsync(db, cancellationToken).ConfigureAwait(false);

            if (!string.Equals(business.Slug, _demoMode.NormalizedSlug, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(business.Slug, TenantService.DefaultBusinessSlug, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("El tenant de demostración no pasó la validación de aislamiento.");
            }

            var baseUsers = await EnsureBaseUsersAsync(db, business.Id, branch.Id, cancellationToken).ConfigureAwait(false);
            ResetWorkspaceCore(business.Id, branch.Id, baseUsers);
            LastResetAtUtc = now;

            _logger.LogInformation("Demo tenant '{Slug}' (BusinessId: {BusinessId}) reset cleanly.", business.Slug, business.Id);
            return new DemoResetResult(
                ResetPerformed: true,
                CooldownActive: false,
                RetryAfterSeconds: 0,
                ResetAtUtc: now);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<User> GetDemoUserAsync(
        DemoAccountRole role,
        CancellationToken cancellationToken = default)
    {
        await EnsureDemoReadyAsync(cancellationToken).ConfigureAwait(false);

        var targetUsername = role == DemoAccountRole.Employee
            ? DemoOptions.DefaultCashierUsername
            : DemoOptions.DefaultOwnerUsername;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var slug = _demoMode.NormalizedSlug;
        var user = await db.Users
            .AsNoTracking()
            .Where(u => u.Business != null &&
                        u.Business.Slug == slug &&
                        u.NormalizedUsername == targetUsername &&
                        u.IsActive)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return user ?? throw new InvalidOperationException("No pudimos preparar la cuenta de demostración.");
    }

    private void EnsureConfiguredAndSafe()
    {
        if (!_isPostgresConfigured)
        {
            throw new InvalidOperationException("El modo demo requiere PostgreSQL configurado.");
        }

        if (!_demoMode.Options.IsSlugSafe)
        {
            throw new InvalidOperationException("El identificador configurado para la demo no está permitido.");
        }

        if (!_demoMode.IsEnabled)
        {
            throw new InvalidOperationException("La demostración pública está desactivada en este entorno.");
        }
    }

    private async Task<(Business Business, Branch Branch)> EnsureBusinessAndBranchAsync(
        GastroDbContext db,
        CancellationToken cancellationToken)
    {
        var slug = _demoMode.NormalizedSlug;
        var business = await db.Businesses
            .Include(b => b.Branches.OrderBy(br => br.Id))
            .FirstOrDefaultAsync(b => b.Slug == slug, cancellationToken)
            .ConfigureAwait(false);

        var now = _utcNow();
        var businessName = string.IsNullOrWhiteSpace(_demoMode.Options.BusinessName)
            ? "Mandil Bistró (Demo)"
            : _demoMode.Options.BusinessName.Trim();

        if (business == null)
        {
            var mainBranch = new Branch
            {
                Code = TenantService.DefaultMainBranchCode,
                Name = TenantService.DefaultMainBranchName,
                Address = "Av. Corrientes 1420, CABA",
                IsMain = true,
                IsActive = true,
                CreatedAtUtc = now
            };

            business = new Business
            {
                Slug = slug,
                Name = businessName,
                TaxCondition = TaxCondition.ResponsableInscripto,
                Cuit = DemoOptions.DemoCuit,
                PlanTier = PlanTier.Local,
                SubscriptionStatus = SubscriptionStatus.Active,
                TrialEndsAtUtc = null,
                CurrentPeriodEndsAtUtc = null,
                IsActive = true,
                CreatedAtUtc = now,
                Branches = [mainBranch]
            };

            db.Businesses.Add(business);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return (business, mainBranch);
        }

        business.Name = businessName;
        business.TaxCondition = TaxCondition.ResponsableInscripto;
        business.Cuit = DemoOptions.DemoCuit;
        business.PlanTier = PlanTier.Local;
        business.SubscriptionStatus = SubscriptionStatus.Active;
        business.TrialEndsAtUtc = null;
        business.CurrentPeriodEndsAtUtc = null;
        business.IsActive = true;

        var branch = business.Branches.FirstOrDefault(b => b.IsMain && b.IsActive)
            ?? business.Branches.FirstOrDefault(b => b.IsActive);

        if (branch == null)
        {
            branch = new Branch
            {
                BusinessId = business.Id,
                Code = TenantService.DefaultMainBranchCode,
                Name = TenantService.DefaultMainBranchName,
                Address = "Av. Corrientes 1420, CABA",
                IsMain = true,
                IsActive = true,
                CreatedAtUtc = now
            };
            db.Branches.Add(branch);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return (business, branch);
    }

    private async Task<List<User>> EnsureBaseUsersAsync(
        GastroDbContext db,
        int businessId,
        int branchId,
        CancellationToken cancellationToken)
    {
        var existingUsers = await db.Users
            .Where(u => u.BusinessId == businessId)
            .OrderBy(u => u.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var owner = EnsureBaseUser(
            db,
            existingUsers,
            businessId,
            branchId,
            DemoOptions.DefaultOwnerUsername,
            "Dueño Demo",
            UserRole.Owner,
            DemoOptions.DefaultOwnerPin);

        var cashier = EnsureBaseUser(
            db,
            existingUsers,
            businessId,
            branchId,
            DemoOptions.DefaultCashierUsername,
            "Cajero Demo",
            UserRole.Employee,
            DemoOptions.DefaultCashierPin);

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _workspaceRegistry?.AdvanceGlobalId("Users", Math.Max(owner.Id, cashier.Id));

        return [owner, cashier];
    }

    private User EnsureBaseUser(
        GastroDbContext db,
        List<User> existingUsers,
        int businessId,
        int branchId,
        string username,
        string displayName,
        UserRole role,
        string pin)
    {
        var existing = existingUsers.FirstOrDefault(u =>
            string.Equals(u.NormalizedUsername, username, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            // Keep existing Id and PasswordHash untouched so active demo cookies/circuits remain valid across resets.
            existing.Username = username;
            existing.NormalizedUsername = username;
            existing.DisplayName = displayName;
            existing.Role = role;
            existing.DefaultBranchId = branchId;
            existing.IsActive = true;
            if (string.IsNullOrWhiteSpace(existing.PinHash) || !BCrypt.Net.BCrypt.Verify(pin, existing.PinHash))
            {
                existing.PinHash = BCrypt.Net.BCrypt.HashPassword(pin);
            }
            return existing;
        }

        // Base demo accounts use random internal secrets because entry happens through /api/auth/demo or PIN switch.
        var randomSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var created = new User
        {
            BusinessId = businessId,
            DefaultBranchId = branchId,
            Username = username,
            NormalizedUsername = username,
            DisplayName = displayName,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(randomSecret),
            PinHash = BCrypt.Net.BCrypt.HashPassword(pin),
            Role = role,
            IsActive = true,
            CreatedAtUtc = _utcNow()
        };

        db.Users.Add(created);
        return created;
    }

    private void ResetWorkspaceCore(int businessId, int branchId, IReadOnlyList<User> baseUsers)
    {
        var snapshot = DataStorageService.CreatePostgresBacked();
        snapshot.AttachGlobalIdAllocator(CreateGlobalAllocator());
        DemoSeedBuilder.Populate(snapshot, baseUsers, _utcNow());
        _bridge.ReplaceTenantWorkspace(snapshot, businessId, branchId, clearPosCartDrafts: true, allBranches: true);
        _workspaceRegistry?.InvalidateTenant(businessId);
    }

    private Func<string, int> CreateGlobalAllocator()
    {
        if (_workspaceRegistry != null)
        {
            return _workspaceRegistry.AllocateGlobalId;
        }

        var localMaxIds = new ConcurrentDictionary<string, int>(_bridge.ReadGlobalMaxIds(), StringComparer.Ordinal);
        return key => localMaxIds.AddOrUpdate(key, 1, (_, current) => checked(current + 1));
    }
}
