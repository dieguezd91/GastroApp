using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Manages business tenants and their branches using short-lived EF Core DbContext instances.</summary>
public class TenantService
{
    public const string DefaultBusinessSlug = "principal";
    public const string DefaultBusinessName = "Mi emprendimiento";
    public const string DefaultMainBranchCode = "principal";
    public const string DefaultMainBranchName = "Casa central";

    private readonly IDbContextFactory<GastroDbContext> _dbFactory;

    public TenantService(IDbContextFactory<GastroDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<IReadOnlyList<Business>> GetBusinessesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Businesses
            .AsNoTracking()
            .Include(b => b.Branches.OrderBy(br => br.Id))
            .OrderBy(b => b.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Branch>> GetBranchesAsync(int businessId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Branches
            .AsNoTracking()
            .Where(b => b.BusinessId == businessId)
            .OrderByDescending(b => b.IsMain)
            .ThenBy(b => b.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<Business> CreateBusinessAsync(
        string slug,
        string name,
        TaxCondition? taxCondition = null,
        string? cuit = null,
        string? mainBranchAddress = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedSlug = BusinessRules.NormalizeSlug(slug);
        var normalizedName = BusinessRules.NormalizeBusinessName(name);
        var validatedTaxCondition = BusinessRules.ValidateTaxCondition(taxCondition);
        var normalizedCuit = BusinessRules.NormalizeOptionalCuit(cuit);
        var normalizedAddress = BusinessRules.NormalizeAddress(mainBranchAddress);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var slugExists = await db.Businesses
            .AsNoTracking()
            .AnyAsync(b => b.Slug == normalizedSlug, cancellationToken);
        if (slugExists)
        {
            throw new InvalidOperationException("Ya existe un negocio con ese identificador.");
        }

        var now = DateTime.UtcNow;
        var business = new Business
        {
            Slug = normalizedSlug,
            Name = normalizedName,
            TaxCondition = validatedTaxCondition,
            Cuit = normalizedCuit,
            IsActive = true,
            CreatedAtUtc = now,
            Branches = new List<Branch>
            {
                new()
                {
                    Code = DefaultMainBranchCode,
                    Name = DefaultMainBranchName,
                    Address = normalizedAddress,
                    IsMain = true,
                    IsActive = true,
                    CreatedAtUtc = now
                }
            }
        };

        db.Businesses.Add(business);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return business;
    }

    public async Task<Business> EnsureDefaultBusinessAsync(
        TaxCondition? legacyTaxCondition = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.Businesses
            .AsNoTracking()
            .Include(b => b.Branches.OrderBy(br => br.Id))
            .OrderBy(b => b.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (existing != null)
        {
            return existing;
        }

        return await CreateBusinessAsync(
            DefaultBusinessSlug,
            DefaultBusinessName,
            legacyTaxCondition,
            cancellationToken: cancellationToken);
    }

    public async Task<Branch> AddBranchAsync(
        int businessId,
        string code,
        string name,
        string? address = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedCode = BusinessRules.NormalizeBranchCode(code);
        var normalizedName = BusinessRules.NormalizeBranchName(name);
        var normalizedAddress = BusinessRules.NormalizeAddress(address);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var businessExists = await db.Businesses
            .AsNoTracking()
            .AnyAsync(b => b.Id == businessId, cancellationToken);
        if (!businessExists)
        {
            throw new InvalidOperationException("El negocio no existe.");
        }

        var codeExists = await db.Branches
            .AsNoTracking()
            .AnyAsync(b => b.BusinessId == businessId && b.Code == normalizedCode, cancellationToken);
        if (codeExists)
        {
            throw new InvalidOperationException("Ya existe una sucursal con ese código en este negocio.");
        }

        var branch = new Branch
        {
            BusinessId = businessId,
            Code = normalizedCode,
            Name = normalizedName,
            Address = normalizedAddress,
            IsMain = false,
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow
        };

        db.Branches.Add(branch);
        await db.SaveChangesAsync(cancellationToken);

        return branch;
    }
}
