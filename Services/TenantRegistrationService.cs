using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

public sealed record BusinessRegistrationResult(Business Business, Branch MainBranch, User Owner);

/// <summary>Atomically registers a new tenant business, its main branch, and its initial owner account.</summary>
public class TenantRegistrationService
{
    private const string WorkspaceInitScope = "workspace_init";

    private readonly IDbContextFactory<GastroDbContext> _dbFactory;
    private readonly TenantWorkspaceRegistry? _workspaceRegistry;
    private readonly DemoModeService? _demoMode;

    public TenantRegistrationService(
        IDbContextFactory<GastroDbContext> dbFactory,
        TenantWorkspaceRegistry? workspaceRegistry = null,
        DemoModeService? demoMode = null)
    {
        _dbFactory = dbFactory;
        _workspaceRegistry = workspaceRegistry;
        _demoMode = demoMode;
    }

    public async Task<BusinessRegistrationResult> RegisterBusinessAsync(
        string businessName,
        string businessSlug,
        string ownerUsername,
        string ownerPassword,
        string? ownerDisplayName = null,
        TaxCondition? taxCondition = null,
        PlanTier? planTier = null,
        CancellationToken cancellationToken = default)
    {
        var trialPlanTier = ValidateTrialPlanTier(planTier);
        var normalizedName = BusinessRules.NormalizeBusinessName(businessName);
        var normalizedSlug = BusinessRules.NormalizeSlug(businessSlug);
        if (_demoMode?.IsDemoSlug(normalizedSlug) == true)
        {
            throw new InvalidOperationException("Ese identificador está reservado para la demostración.");
        }
        var validatedTaxCondition = BusinessRules.ValidateTaxCondition(taxCondition);
        var validatedUsername = TenantUserService.NormalizeAndValidateUsername(ownerUsername);
        TenantUserService.ValidatePassword(ownerPassword);
        var normalizedDisplayName = string.IsNullOrWhiteSpace(ownerDisplayName)
            ? validatedUsername
            : ownerDisplayName.Trim();
        if (normalizedDisplayName.Length > 120)
        {
            normalizedDisplayName = normalizedDisplayName[..120];
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var slugExists = await db.Businesses
            .AsNoTracking()
            .AnyAsync(b => b.Slug == normalizedSlug, cancellationToken);
        if (slugExists)
        {
            throw new InvalidOperationException("Ya existe un negocio registrado con ese identificador.");
        }

        var now = DateTime.UtcNow;
        var mainBranch = new Branch
        {
            Code = TenantService.DefaultMainBranchCode,
            Name = TenantService.DefaultMainBranchName,
            Address = string.Empty,
            IsMain = true,
            IsActive = true,
            CreatedAtUtc = now
        };

        var business = new Business
        {
            Slug = normalizedSlug,
            Name = normalizedName,
            TaxCondition = validatedTaxCondition,
            Cuit = string.Empty,
            PlanTier = trialPlanTier,
            SubscriptionStatus = SubscriptionStatus.Trial,
            TrialEndsAtUtc = now.Add(TenantService.DefaultTrialDuration),
            IsActive = true,
            CreatedAtUtc = now,
            Branches = new List<Branch> { mainBranch }
        };

        db.Businesses.Add(business);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            if (await db.Businesses.AsNoTracking().AnyAsync(b => b.Slug == normalizedSlug, cancellationToken))
            {
                throw new InvalidOperationException("Ya existe un negocio registrado con ese identificador.");
            }
            throw;
        }

        var owner = new User
        {
            BusinessId = business.Id,
            DefaultBranchId = mainBranch.Id,
            Username = validatedUsername,
            NormalizedUsername = validatedUsername.ToLowerInvariant(),
            DisplayName = normalizedDisplayName,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(ownerPassword),
            Role = UserRole.Owner,
            IsActive = true,
            CreatedAtUtc = now
        };

        db.Users.Add(owner);
        db.IdempotencyRecords.Add(new IdempotencyRecord
        {
            BusinessId = business.Id,
            BranchId = mainBranch.Id,
            OperationScope = WorkspaceInitScope,
            ClientOperationId = Guid.Empty,
            PayloadHash = "initialized",
            ResourceId = business.Id,
            CreatedAtUtc = now
        });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        _workspaceRegistry?.AdvanceGlobalId("Users", owner.Id);
        return new BusinessRegistrationResult(business, mainBranch, owner);
    }

    /// <summary>The trial runs on the plan chosen at signup; only plans sold online can be chosen.</summary>
    private static PlanTier ValidateTrialPlanTier(PlanTier? planTier)
    {
        if (planTier is null)
        {
            return PlanTier.Recetas;
        }

        if (!Enum.IsDefined(planTier.Value) || !BillingPlanCatalog.Get(planTier.Value).IsAvailableForCheckout)
        {
            throw new InvalidOperationException("El plan elegido no está disponible para nuevos negocios.");
        }

        return planTier.Value;
    }
}
