using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Data;

/// <summary>Entity Framework Core DbContext for GastroApp's PostgreSQL persistence.</summary>
public class GastroDbContext : DbContext
{
    public GastroDbContext(DbContextOptions<GastroDbContext> options) : base(options)
    {
    }

    public DbSet<Business> Businesses => Set<Business>();
    public DbSet<Branch> Branches => Set<Branch>();
    public DbSet<User> Users => Set<User>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        PrepareAuditAndNormalization();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        PrepareAuditAndNormalization();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void PrepareAuditAndNormalization()
    {
        var utcNow = DateTime.UtcNow;

        foreach (var entry in ChangeTracker.Entries<User>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                entry.Entity.Username = (entry.Entity.Username ?? string.Empty).Trim();
                entry.Entity.NormalizedUsername = entry.Entity.Username.ToLowerInvariant();
            }

            if (entry.State == EntityState.Added && entry.Entity.CreatedAtUtc == default)
            {
                entry.Entity.CreatedAtUtc = utcNow;
            }
        }

        foreach (var entry in ChangeTracker.Entries<Business>())
        {
            if (entry.State == EntityState.Added && entry.Entity.CreatedAtUtc == default)
            {
                entry.Entity.CreatedAtUtc = utcNow;
            }
        }

        foreach (var entry in ChangeTracker.Entries<Branch>())
        {
            if (entry.State == EntityState.Added && entry.Entity.CreatedAtUtc == default)
            {
                entry.Entity.CreatedAtUtc = utcNow;
            }
        }

        foreach (var entry in ChangeTracker.Entries<UserSession>())
        {
            if (entry.State == EntityState.Added && entry.Entity.CreatedAtUtc == default)
            {
                entry.Entity.CreatedAtUtc = utcNow;
            }
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Business>(entity =>
        {
            entity.ToTable("Businesses");
            entity.HasKey(b => b.Id);

            entity.Property(b => b.Slug)
                .IsRequired()
                .HasMaxLength(BusinessRules.SlugMaxLength);

            entity.Property(b => b.Name)
                .IsRequired()
                .HasMaxLength(BusinessRules.NameMaxLength);

            entity.Property(b => b.Cuit)
                .IsRequired()
                .HasMaxLength(11)
                .HasDefaultValue(string.Empty);

            entity.Property(b => b.IsActive)
                .HasDefaultValue(true);

            entity.Property(b => b.CreatedAtUtc)
                .IsRequired();

            entity.HasIndex(b => b.Slug)
                .IsUnique();
        });

        modelBuilder.Entity<Branch>(entity =>
        {
            entity.ToTable("Branches");
            entity.HasKey(b => b.Id);

            entity.Property(b => b.Code)
                .IsRequired()
                .HasMaxLength(BusinessRules.BranchCodeMaxLength);

            entity.Property(b => b.Name)
                .IsRequired()
                .HasMaxLength(BusinessRules.NameMaxLength);

            entity.Property(b => b.Address)
                .IsRequired()
                .HasMaxLength(BusinessRules.AddressMaxLength)
                .HasDefaultValue(string.Empty);

            entity.Property(b => b.IsMain)
                .HasDefaultValue(false);

            entity.Property(b => b.IsActive)
                .HasDefaultValue(true);

            entity.Property(b => b.CreatedAtUtc)
                .IsRequired();

            entity.HasOne(b => b.Business)
                .WithMany(x => x.Branches)
                .HasForeignKey(b => b.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(b => new { b.BusinessId, b.Code })
                .IsUnique();

            entity.HasIndex(b => b.BusinessId)
                .IsUnique()
                .HasDatabaseName("IX_Branches_BusinessId_SingleMain")
                .HasFilter("\"IsMain\" = true");
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("Users");
            entity.HasKey(u => u.Id);

            entity.Property(u => u.Username)
                .IsRequired()
                .HasMaxLength(64);

            entity.Property(u => u.NormalizedUsername)
                .IsRequired()
                .HasMaxLength(64);

            entity.Property(u => u.DisplayName)
                .IsRequired()
                .HasMaxLength(120)
                .HasDefaultValue(string.Empty);

            entity.Property(u => u.PasswordHash)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(u => u.PinHash)
                .HasMaxLength(120);

            entity.Property(u => u.IsActive)
                .HasDefaultValue(true);

            entity.Property(u => u.CreatedAtUtc)
                .IsRequired();

            entity.HasOne(u => u.Business)
                .WithMany()
                .HasForeignKey(u => u.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(u => u.DefaultBranch)
                .WithMany()
                .HasForeignKey(u => u.DefaultBranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(u => new { u.BusinessId, u.NormalizedUsername })
                .IsUnique();
        });

        modelBuilder.Entity<UserSession>(entity =>
        {
            entity.ToTable("UserSessions");
            entity.HasKey(s => s.Id);

            entity.Property(s => s.TokenHash)
                .IsRequired()
                .HasMaxLength(64);

            entity.Property(s => s.PasswordHashSnapshot)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(s => s.DeviceLabel)
                .IsRequired()
                .HasMaxLength(120)
                .HasDefaultValue(string.Empty);

            entity.Property(s => s.RevokedReason)
                .HasMaxLength(160);

            entity.Property(s => s.CreatedAtUtc)
                .IsRequired();

            entity.Property(s => s.LastSeenAtUtc)
                .IsRequired();

            entity.Property(s => s.ExpiresAtUtc)
                .IsRequired();

            entity.HasOne(s => s.Business)
                .WithMany()
                .HasForeignKey(s => s.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(s => s.Branch)
                .WithMany()
                .HasForeignKey(s => s.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(s => s.TokenHash)
                .IsUnique();

            entity.HasIndex(s => new { s.BusinessId, s.UserId, s.RevokedAtUtc });
        });
    }
}
