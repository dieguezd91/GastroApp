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
    public DbSet<ProductCategory> ProductCategories => Set<ProductCategory>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Recipe> Recipes => Set<Recipe>();
    public DbSet<RecipeIngredient> RecipeIngredients => Set<RecipeIngredient>();
    public DbSet<Ingredient> Ingredients => Set<Ingredient>();
    public DbSet<StockMovement> StockMovements => Set<StockMovement>();
    public DbSet<StockCount> StockCounts => Set<StockCount>();
    public DbSet<StockCountLine> StockCountLines => Set<StockCountLine>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceItem> InvoiceItems => Set<InvoiceItem>();
    public DbSet<InvoiceTax> InvoiceTaxes => Set<InvoiceTax>();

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

        foreach (var entry in ChangeTracker.Entries<ProductCategory>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                entry.Entity.Name = (entry.Entity.Name ?? string.Empty).Trim();
                entry.Entity.NormalizedName = entry.Entity.Name.ToLowerInvariant();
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

        modelBuilder.Entity<ProductCategory>(entity =>
        {
            entity.ToTable("ProductCategories");
            entity.HasKey(c => c.Id);

            entity.Property(c => c.Name)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(c => c.NormalizedName)
                .IsRequired()
                .HasMaxLength(120);

            entity.HasOne(c => c.Business)
                .WithMany()
                .HasForeignKey(c => c.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(c => new { c.BusinessId, c.NormalizedName })
                .IsUnique()
                .HasDatabaseName("IX_ProductCategories_BusinessId_NormalizedName");
        });

        modelBuilder.Entity<Recipe>(entity =>
        {
            entity.ToTable("Recipes");
            entity.HasKey(r => r.Id);

            entity.Property(r => r.Name)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(r => r.TotalCost).HasPrecision(18, 4);
            entity.Property(r => r.UnitCost).HasPrecision(18, 4);
            entity.Property(r => r.LastCalculatedCost).HasPrecision(18, 4);

            entity.Property(r => r.CostIndicator)
                .IsRequired()
                .HasMaxLength(16)
                .HasDefaultValue("green");

            entity.HasOne(r => r.Business)
                .WithMany()
                .HasForeignKey(r => r.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasMany(r => r.Ingredients)
                .WithOne(ri => ri.Recipe)
                .HasForeignKey(ri => ri.RecipeId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(r => new { r.BusinessId, r.Name });
        });

        modelBuilder.Entity<RecipeIngredient>(entity =>
        {
            entity.ToTable("RecipeIngredients");
            entity.HasKey(ri => ri.Id);

            entity.Property(ri => ri.IngredientName)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(ri => ri.Unit)
                .IsRequired()
                .HasMaxLength(32);

            entity.Property(ri => ri.Quantity).HasPrecision(18, 4);
            entity.Property(ri => ri.UnitPrice).HasPrecision(18, 4);
            entity.Property(ri => ri.Subtotal).HasPrecision(18, 4);

            entity.HasOne(ri => ri.Ingredient)
                .WithMany()
                .HasForeignKey(ri => ri.IngredientId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Product>(entity =>
        {
            entity.ToTable("Products");
            entity.HasKey(p => p.Id);

            entity.Property(p => p.Name)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(p => p.Price).HasPrecision(18, 2);
            entity.Property(p => p.Cost).HasPrecision(18, 4);
            entity.Property(p => p.IsActive).HasDefaultValue(true);

            entity.Ignore(p => p.Margin);
            entity.Ignore(p => p.MarginColor);

            entity.HasOne(p => p.Business)
                .WithMany()
                .HasForeignKey(p => p.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(p => p.Category)
                .WithMany()
                .HasForeignKey(p => p.CategoryId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(p => p.Recipe)
                .WithMany()
                .HasForeignKey(p => p.RecipeId)
                .HasConstraintName("FK_Products_Recipes_RecipeId")
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(p => new { p.BusinessId, p.IsActive });
        });

        modelBuilder.Entity<Ingredient>(entity =>
        {
            entity.ToTable("Ingredients");
            entity.HasKey(i => i.Id);

            entity.Property(i => i.Name)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(i => i.Unit)
                .IsRequired()
                .HasMaxLength(32);

            entity.Property(i => i.IsActive).HasDefaultValue(true);
            entity.Property(i => i.CurrentStock).HasPrecision(18, 4);
            entity.Property(i => i.MinStock).HasPrecision(18, 4);

            entity.Ignore(i => i.StockIndicator);

            entity.HasOne(i => i.Business)
                .WithMany()
                .HasForeignKey(i => i.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(i => i.Branch)
                .WithMany()
                .HasForeignKey(i => i.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(i => new { i.BusinessId, i.BranchId, i.IsActive });
        });

        modelBuilder.Entity<StockCount>(entity =>
        {
            entity.ToTable("StockCounts");
            entity.HasKey(c => c.Id);

            entity.Property(c => c.Username)
                .IsRequired()
                .HasMaxLength(64);

            entity.Property(c => c.Notes)
                .HasMaxLength(500);

            entity.HasOne(c => c.Business)
                .WithMany()
                .HasForeignKey(c => c.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(c => c.Branch)
                .WithMany()
                .HasForeignKey(c => c.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasMany(c => c.Lines)
                .WithOne()
                .HasForeignKey(l => l.StockCountId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StockCountLine>(entity =>
        {
            entity.ToTable("StockCountLines");
            entity.HasKey(l => l.Id);

            entity.Property(l => l.IngredientName)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(l => l.Unit)
                .IsRequired()
                .HasMaxLength(32);

            entity.Property(l => l.ExpectedStock).HasPrecision(18, 4);
            entity.Property(l => l.CountedStock).HasPrecision(18, 4);
            entity.Property(l => l.Difference).HasPrecision(18, 4);
            entity.Property(l => l.Reason).HasMaxLength(300);
        });

        modelBuilder.Entity<StockMovement>(entity =>
        {
            entity.ToTable("StockMovements");
            entity.HasKey(m => m.Id);

            entity.Property(m => m.Quantity).HasPrecision(18, 4);
            entity.Property(m => m.PreviousStock).HasPrecision(18, 4);
            entity.Property(m => m.ResultingStock).HasPrecision(18, 4);

            entity.Property(m => m.Unit)
                .IsRequired()
                .HasMaxLength(32);

            entity.Property(m => m.Reason).HasMaxLength(300);
            entity.Property(m => m.Username).HasMaxLength(64);

            entity.HasOne(m => m.Business)
                .WithMany()
                .HasForeignKey(m => m.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(m => m.Branch)
                .WithMany()
                .HasForeignKey(m => m.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(m => m.Ingredient)
                .WithMany()
                .HasForeignKey(m => m.IngredientId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(m => new { m.BusinessId, m.BranchId, m.IngredientId, m.Date });
        });

        modelBuilder.Entity<Supplier>(entity =>
        {
            entity.ToTable("Suppliers");
            entity.HasKey(s => s.Id);

            entity.Property(s => s.Name)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(s => s.Cuit)
                .IsRequired()
                .HasMaxLength(11)
                .HasDefaultValue(string.Empty);

            entity.Ignore(s => s.HasFiscalData);

            entity.HasOne(s => s.Business)
                .WithMany()
                .HasForeignKey(s => s.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(s => new { s.BusinessId, s.Cuit })
                .IsUnique()
                .HasDatabaseName("IX_Suppliers_BusinessId_Cuit")
                .HasFilter("\"Cuit\" <> ''");
        });

        modelBuilder.Entity<Invoice>(entity =>
        {
            entity.ToTable("Invoices");
            entity.HasKey(i => i.Id);

            entity.Property(i => i.InvoiceNumber)
                .IsRequired()
                .HasMaxLength(64)
                .HasDefaultValue(string.Empty);

            entity.Property(i => i.Notes)
                .IsRequired()
                .HasMaxLength(500)
                .HasDefaultValue(string.Empty);

            entity.Property(i => i.ContainedVat).HasPrecision(18, 2);
            entity.Property(i => i.Status).HasDefaultValue(InvoiceStatus.Active);
            entity.Property(i => i.CancelledByUsername).HasMaxLength(64);
            entity.Property(i => i.CancellationReason).HasMaxLength(300);

            entity.Ignore(i => i.NetTotal);
            entity.Ignore(i => i.VatByRate);
            entity.Ignore(i => i.VatTotal);
            entity.Ignore(i => i.OtherTaxesTotal);
            entity.Ignore(i => i.Total);

            entity.HasOne(i => i.Business)
                .WithMany()
                .HasForeignKey(i => i.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(i => i.Branch)
                .WithMany()
                .HasForeignKey(i => i.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(i => i.Supplier)
                .WithMany()
                .HasForeignKey(i => i.SupplierId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne<Invoice>()
                .WithMany()
                .HasForeignKey(i => i.ReplacesInvoiceId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasMany(i => i.Items)
                .WithOne()
                .HasForeignKey(item => item.InvoiceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(i => i.OtherTaxes)
                .WithOne()
                .HasForeignKey(t => t.InvoiceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(i => new { i.BusinessId, i.BranchId, i.Status, i.Date });
        });

        modelBuilder.Entity<InvoiceItem>(entity =>
        {
            entity.ToTable("InvoiceItems");
            entity.HasKey(item => item.Id);

            entity.Property(item => item.IngredientName)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(item => item.Unit)
                .IsRequired()
                .HasMaxLength(32);

            entity.Property(item => item.Quantity).HasPrecision(18, 4);
            entity.Property(item => item.UnitPrice).HasPrecision(18, 4);
            entity.Property(item => item.VatRate).HasPrecision(5, 2);

            entity.Ignore(item => item.Subtotal);

            entity.HasOne(item => item.Ingredient)
                .WithMany()
                .HasForeignKey(item => item.IngredientId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InvoiceTax>(entity =>
        {
            entity.ToTable("InvoiceTaxes");
            entity.HasKey(t => t.Id);

            entity.Property(t => t.Detail)
                .IsRequired()
                .HasMaxLength(120)
                .HasDefaultValue(string.Empty);

            entity.Property(t => t.Amount).HasPrecision(18, 2);
        });
    }
}
