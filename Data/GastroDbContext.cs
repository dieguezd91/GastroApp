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
    }
}
