using GastroApp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace GastroApp.Data;

/// <summary>Entity Framework Core DbContext for GastroApp's PostgreSQL persistence.</summary>
public class GastroDbContext : DbContext
{
    public GastroDbContext(DbContextOptions<GastroDbContext> options) : base(options)
    {
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    public DbSet<Business> Businesses => Set<Business>();
    public DbSet<Branch> Branches => Set<Branch>();
    public DbSet<User> Users => Set<User>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<ProductCategory> ProductCategories => Set<ProductCategory>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<ProductOptionGroup> ProductOptionGroups => Set<ProductOptionGroup>();
    public DbSet<ProductOptionItem> ProductOptionItems => Set<ProductOptionItem>();
    public DbSet<Recipe> Recipes => Set<Recipe>();
    public DbSet<RecipeIngredient> RecipeIngredients => Set<RecipeIngredient>();
    public DbSet<RecipeSubRecipe> RecipeSubRecipes => Set<RecipeSubRecipe>();
    public DbSet<Ingredient> Ingredients => Set<Ingredient>();
    public DbSet<StockMovement> StockMovements => Set<StockMovement>();
    public DbSet<StockCount> StockCounts => Set<StockCount>();
    public DbSet<StockCountLine> StockCountLines => Set<StockCountLine>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceItem> InvoiceItems => Set<InvoiceItem>();
    public DbSet<InvoiceTax> InvoiceTaxes => Set<InvoiceTax>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<CashRegister> CashRegisters => Set<CashRegister>();
    public DbSet<CashMovement> CashMovements => Set<CashMovement>();
    public DbSet<CashCount> CashCounts => Set<CashCount>();
    public DbSet<CashCountLine> CashCountLines => Set<CashCountLine>();
    public DbSet<DailySummary> DailySummaries => Set<DailySummary>();
    public DbSet<Sale> Sales => Set<Sale>();
    public DbSet<SaleItem> SaleItems => Set<SaleItem>();
    public DbSet<SalePayment> SalePayments => Set<SalePayment>();
    public DbSet<SaleStockConsumption> SaleStockConsumptions => Set<SaleStockConsumption>();
    public DbSet<SaleRefund> SaleRefunds => Set<SaleRefund>();
    public DbSet<AccountPayment> AccountPayments => Set<AccountPayment>();
    public DbSet<SaleRefundLine> SaleRefundLines => Set<SaleRefundLine>();
    public DbSet<SaleRefundPayment> SaleRefundPayments => Set<SaleRefundPayment>();
    public DbSet<PosCartDraft> PosCartDrafts => Set<PosCartDraft>();
    public DbSet<PosCartDraftLine> PosCartDraftLines => Set<PosCartDraftLine>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<TableAccount> TableAccounts => Set<TableAccount>();
    public DbSet<ProductionOrder> ProductionOrders => Set<ProductionOrder>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<WorkspaceBackup> WorkspaceBackups => Set<WorkspaceBackup>();
    public DbSet<BusinessSubscription> BusinessSubscriptions => Set<BusinessSubscription>();
    public DbSet<BillingWebhookEvent> BillingWebhookEvents => Set<BillingWebhookEvent>();
    public DbSet<FiscalDocument> FiscalDocuments => Set<FiscalDocument>();
    public DbSet<ArcaAccessTicket> ArcaAccessTickets => Set<ArcaAccessTicket>();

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

        foreach (var entry in ChangeTracker.Entries<BusinessSubscription>())
        {
            if (entry.State == EntityState.Added && entry.Entity.CreatedAtUtc == default)
            {
                entry.Entity.CreatedAtUtc = utcNow;
            }

            if (entry.State is EntityState.Added or EntityState.Modified && entry.Entity.UpdatedAtUtc == default)
            {
                entry.Entity.UpdatedAtUtc = utcNow;
            }
        }

        foreach (var entry in ChangeTracker.Entries<BillingWebhookEvent>())
        {
            if (entry.State == EntityState.Added && entry.Entity.ReceivedAtUtc == default)
            {
                entry.Entity.ReceivedAtUtc = utcNow;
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

            entity.Property(b => b.PlanTier)
                .IsRequired()
                .HasDefaultValue(PlanTier.Recetas);

            entity.Property(b => b.SubscriptionStatus)
                .IsRequired()
                .HasDefaultValue(SubscriptionStatus.Trial);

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

            entity.Property(b => b.PublicMenuCode).HasMaxLength(Branch.MaxPublicMenuCodeLength);
            entity.HasIndex(b => b.PublicMenuCode).IsUnique();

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

            entity.Property(c => c.PreparationArea).HasMaxLength(BusinessOperationalSettings.MaxPreparationAreaNameLength);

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

            entity.Property(r => r.WastePercent).HasPrecision(5, 2).HasDefaultValue(0m);
            entity.Property(r => r.TotalCost).HasPrecision(18, 4);
            entity.Property(r => r.UnitCost).HasPrecision(18, 4);
            entity.Property(r => r.LastCalculatedCost).HasPrecision(18, 4);
            entity.Property(r => r.HasUnknownCost).HasDefaultValue(false);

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

            entity.HasMany(r => r.SubRecipes)
                .WithOne(sr => sr.Recipe)
                .HasForeignKey(sr => sr.RecipeId)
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
            entity.Property(ri => ri.WastePercent).HasPrecision(5, 2).HasDefaultValue(0m);
            entity.Property(ri => ri.UnitPrice).HasPrecision(18, 4);
            entity.Property(ri => ri.Subtotal).HasPrecision(18, 4);
            entity.Ignore(ri => ri.HasUnknownCost);

            entity.HasOne(ri => ri.Ingredient)
                .WithMany()
                .HasForeignKey(ri => ri.IngredientId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RecipeSubRecipe>(entity =>
        {
            entity.ToTable("RecipeSubRecipes");
            entity.HasKey(sr => sr.Id);

            entity.Property(sr => sr.SubRecipeName)
                .IsRequired()
                .HasMaxLength(120)
                .HasDefaultValue(string.Empty);

            entity.Property(sr => sr.Quantity).HasPrecision(18, 4);
            entity.Property(sr => sr.WastePercent).HasPrecision(5, 2).HasDefaultValue(0m);
            entity.Property(sr => sr.UnitCost).HasPrecision(18, 4);
            entity.Property(sr => sr.Subtotal).HasPrecision(18, 4);
            entity.Ignore(sr => sr.HasUnknownCost);

            entity.HasOne(sr => sr.SubRecipe)
                .WithMany()
                .HasForeignKey(sr => sr.SubRecipeId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(sr => new { sr.RecipeId, sr.SubRecipeId })
                .IsUnique();
        });

        modelBuilder.Entity<Product>(entity =>
        {
            entity.ToTable("Products");
            entity.HasKey(p => p.Id);

            entity.Property(p => p.Name)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(p => p.Price).HasPrecision(18, 2);
            entity.Property(p => p.TakeawayPrice).HasPrecision(18, 2);
            entity.Property(p => p.Cost).HasPrecision(18, 4);
            entity.Property(p => p.IsActive).HasDefaultValue(true);
            // No model default: EF would treat 0 % as "unset" and let the database store 21. The migration backfills 21.
            entity.Property(p => p.VatRate).HasPrecision(5, 2);
            entity.Property(p => p.Description).HasMaxLength(Product.MaxDescriptionLength);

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

            entity.HasMany(p => p.OptionGroups)
                .WithOne(g => g.Product)
                .HasForeignKey(g => g.ProductId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(p => new { p.BusinessId, p.IsActive });
        });

        modelBuilder.Entity<ProductOptionGroup>(entity =>
        {
            entity.ToTable("ProductOptionGroups");
            entity.HasKey(g => g.Id);

            entity.Property(g => g.Name)
                .IsRequired()
                .HasMaxLength(120);

            entity.HasMany(g => g.Options)
                .WithOne(o => o.OptionGroup)
                .HasForeignKey(o => o.OptionGroupId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(g => new { g.ProductId, g.SortOrder });
        });

        modelBuilder.Entity<ProductOptionItem>(entity =>
        {
            entity.ToTable("ProductOptionItems");
            entity.HasKey(o => o.Id);

            entity.Property(o => o.Name)
                .IsRequired()
                .HasMaxLength(120);

            entity.Property(o => o.PriceDelta).HasPrecision(18, 2);
            entity.Property(o => o.IsActive).HasDefaultValue(true);

            entity.HasIndex(o => new { o.OptionGroupId, o.SortOrder });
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
            // Without foreign key: a recipe already points to its ingredients. RecipeService clears it.
            entity.HasIndex(i => new { i.BranchId, i.RecipeId }).IsUnique().HasFilter("\"RecipeId\" IS NOT NULL");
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

        modelBuilder.Entity<IdempotencyRecord>(entity =>
        {
            entity.ToTable("IdempotencyRecords");
            entity.HasKey(r => r.Id);

            entity.Property(r => r.OperationScope)
                .IsRequired()
                .HasMaxLength(64);

            entity.Property(r => r.PayloadHash)
                .IsRequired()
                .HasMaxLength(64);

            entity.HasOne(r => r.Business)
                .WithMany()
                .HasForeignKey(r => r.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(r => r.Branch)
                .WithMany()
                .HasForeignKey(r => r.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(r => new { r.BusinessId, r.OperationScope, r.ClientOperationId })
                .IsUnique()
                .HasDatabaseName("IX_IdempotencyRecords_BusinessId_Scope_ClientOpId");
        });

        modelBuilder.Entity<CashRegister>(entity =>
        {
            entity.ToTable("CashRegisters");
            entity.HasKey(r => r.Id);

            entity.Property(r => r.OpenedByUsername).HasMaxLength(64);
            entity.Ignore(r => r.Handovers);
            entity.Ignore(r => r.Responsible);
            entity.Property(r => r.PointName).IsRequired().HasMaxLength(BusinessOperationalSettings.MaxCashPointNameLength);
            entity.Property(r => r.InitialAmount).HasPrecision(18, 4);
            entity.Property(r => r.FinalAmount).HasPrecision(18, 4);
            entity.Property(r => r.ExpectedAmount).HasPrecision(18, 4);
            entity.Ignore(r => r.Difference);

            entity.HasOne(r => r.Business)
                .WithMany()
                .HasForeignKey(r => r.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(r => r.Branch)
                .WithMany()
                .HasForeignKey(r => r.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(r => new { r.BusinessId, r.BranchId, r.OpenDate });

            entity.HasIndex(r => new { r.BusinessId, r.BranchId, r.PointName })
                .IsUnique()
                .HasDatabaseName("IX_CashRegisters_SingleOpenPerPoint")
                .HasFilter("\"IsOpen\" = true");
        });

        modelBuilder.Entity<CashMovement>(entity =>
        {
            entity.ToTable("CashMovements");
            entity.HasKey(m => m.Id);

            entity.Property(m => m.Amount).HasPrecision(18, 4);
            entity.Property(m => m.Username).HasMaxLength(64);
            entity.Property(m => m.Reason).HasMaxLength(300);

            entity.HasOne(m => m.Business)
                .WithMany()
                .HasForeignKey(m => m.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(m => m.Branch)
                .WithMany()
                .HasForeignKey(m => m.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(m => m.CashRegister)
                .WithMany()
                .HasForeignKey(m => m.CashRegisterId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(m => new { m.BusinessId, m.BranchId, m.CashRegisterId, m.Date });

            entity.HasIndex(m => new { m.BusinessId, m.ClientOperationId })
                .IsUnique()
                .HasDatabaseName("IX_CashMovements_BusinessId_ClientOperationId")
                .HasFilter("\"ClientOperationId\" IS NOT NULL");
        });

        modelBuilder.Entity<CashCount>(entity =>
        {
            entity.ToTable("CashCounts");
            entity.HasKey(c => c.Id);

            entity.Property(c => c.Username)
                .IsRequired()
                .HasMaxLength(64);
            entity.Property(c => c.Reason).HasMaxLength(300);
            entity.Property(c => c.ExpectedAmount).HasPrecision(18, 4);
            entity.Property(c => c.CountedAmount).HasPrecision(18, 4);
            entity.Property(c => c.Difference).HasPrecision(18, 4);

            entity.HasOne(c => c.Business)
                .WithMany()
                .HasForeignKey(c => c.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(c => c.Branch)
                .WithMany()
                .HasForeignKey(c => c.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(c => c.CashRegister)
                .WithMany()
                .HasForeignKey(c => c.CashRegisterId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasMany(c => c.Lines)
                .WithOne()
                .HasForeignKey(l => l.CashCountId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(c => c.CashRegisterId)
                .IsUnique()
                .HasDatabaseName("IX_CashCounts_CashRegisterId");

            entity.HasIndex(c => new { c.BusinessId, c.ClientOperationId })
                .IsUnique()
                .HasDatabaseName("IX_CashCounts_BusinessId_ClientOperationId")
                .HasFilter("\"ClientOperationId\" IS NOT NULL");
        });

        modelBuilder.Entity<CashCountLine>(entity =>
        {
            entity.ToTable("CashCountLines");
            entity.HasKey(l => l.Id);

            entity.Property(l => l.Denomination).HasPrecision(18, 4);
            entity.Property(l => l.Subtotal).HasPrecision(18, 4);
        });

        modelBuilder.Entity<DailySummary>(entity =>
        {
            entity.ToTable("DailySummaries");
            entity.HasKey(s => s.Id);

            entity.Property(s => s.TopProduct)
                .IsRequired()
                .HasMaxLength(120)
                .HasDefaultValue(string.Empty);

            entity.Property(s => s.TotalSales).HasPrecision(18, 4);
            entity.Property(s => s.InitialCash).HasPrecision(18, 4);
            entity.Property(s => s.FinalCash).HasPrecision(18, 4);
            entity.Property(s => s.Difference).HasPrecision(18, 4);

            entity.HasOne(s => s.Business)
                .WithMany()
                .HasForeignKey(s => s.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(s => s.Branch)
                .WithMany()
                .HasForeignKey(s => s.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(s => s.CashRegister)
                .WithMany()
                .HasForeignKey(s => s.CashRegisterId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(s => new { s.BusinessId, s.BranchId, s.Date });
        });

        modelBuilder.Entity<Sale>(entity =>
        {
            entity.ToTable("Sales");
            entity.HasKey(s => s.Id);

            entity.Property(s => s.CreatedByUsername).HasMaxLength(64);
            entity.Property(s => s.CancellationReason).HasMaxLength(300);
            entity.Property(s => s.CancelledByUsername).HasMaxLength(64);
            entity.Property(s => s.DiscountAuthorizedByUsername).HasMaxLength(64);
            entity.Property(s => s.LastReceiptPrintedByUsername).HasMaxLength(64);
            entity.Property(s => s.DiscountValue).HasPrecision(18, 4);

            entity.Ignore(s => s.Subtotal);
            entity.Ignore(s => s.DiscountAmount);
            entity.Ignore(s => s.Total);

            entity.HasOne(s => s.Business)
                .WithMany()
                .HasForeignKey(s => s.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(s => s.Branch)
                .WithMany()
                .HasForeignKey(s => s.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(s => s.CashRegister)
                .WithMany()
                .HasForeignKey(s => s.CashRegisterId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasMany(s => s.Items)
                .WithOne()
                .HasForeignKey(i => i.SaleId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(s => s.Payments)
                .WithOne()
                .HasForeignKey(p => p.SaleId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(s => s.StockConsumption)
                .WithOne()
                .HasForeignKey(c => c.SaleId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(s => new { s.BusinessId, s.BranchId, s.Date });

            entity.HasIndex(s => new { s.BusinessId, s.ClientOperationId })
                .IsUnique()
                .HasDatabaseName("IX_Sales_BusinessId_ClientOperationId")
                .HasFilter("\"ClientOperationId\" IS NOT NULL");
        });

        modelBuilder.Entity<SaleItem>(entity =>
        {
            entity.ToTable("SaleItems");
            entity.HasKey(i => i.Id);

            entity.Property(i => i.ProductName)
                .IsRequired()
                .HasMaxLength(120);
            entity.Property(i => i.Notes).HasMaxLength(500);
            entity.Property(i => i.SelectedOptionsSummary).HasMaxLength(500);
            entity.Property(i => i.Price).HasPrecision(18, 4);
            entity.Property(i => i.DiscountValue).HasPrecision(18, 4);
            entity.Property(i => i.VatRate).HasPrecision(5, 2);
            entity.Property(i => i.UnitCost).HasPrecision(18, 4);

            entity.Ignore(i => i.EffectiveVatRate);
            entity.Ignore(i => i.GrossSubtotal);
            entity.Ignore(i => i.DiscountAmount);
            entity.Ignore(i => i.Subtotal);

            entity.HasMany(i => i.StockConsumption)
                .WithOne()
                .HasForeignKey(c => c.SaleItemId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(i => new { i.SaleId, i.LineIndex });
        });

        modelBuilder.Entity<SalePayment>(entity =>
        {
            entity.ToTable("SalePayments");
            entity.HasKey(p => p.Id);

            entity.Property(p => p.Amount).HasPrecision(18, 4);
            entity.Property(p => p.ReceivedAmount).HasPrecision(18, 4);
            entity.Property(p => p.TipAmount).HasPrecision(18, 4);
            entity.Ignore(p => p.Change);
        });

        modelBuilder.Entity<SaleStockConsumption>(entity =>
        {
            entity.ToTable("SaleStockConsumptions");
            entity.HasKey(c => c.Id);

            entity.Property(c => c.Quantity).HasPrecision(18, 4);
            entity.Property(c => c.Unit)
                .IsRequired()
                .HasMaxLength(32);
        });

        modelBuilder.Entity<SaleRefund>(entity =>
        {
            entity.ToTable("SaleRefunds");
            entity.HasKey(r => r.Id);

            entity.Property(r => r.Username)
                .IsRequired()
                .HasMaxLength(64);
            entity.Property(r => r.Reason)
                .IsRequired()
                .HasMaxLength(300);
            entity.Property(r => r.Total).HasPrecision(18, 4);

            entity.HasOne(r => r.Business)
                .WithMany()
                .HasForeignKey(r => r.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(r => r.Branch)
                .WithMany()
                .HasForeignKey(r => r.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(r => r.Sale)
                .WithMany()
                .HasForeignKey(r => r.SaleId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(r => r.CashRegister)
                .WithMany()
                .HasForeignKey(r => r.CashRegisterId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasMany(r => r.Lines)
                .WithOne()
                .HasForeignKey(l => l.SaleRefundId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(r => r.Payments)
                .WithOne()
                .HasForeignKey(p => p.SaleRefundId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(r => new { r.BusinessId, r.BranchId, r.SaleId });

            entity.HasIndex(r => new { r.BusinessId, r.ClientOperationId })
                .IsUnique()
                .HasDatabaseName("IX_SaleRefunds_BusinessId_ClientOperationId")
                .HasFilter("\"ClientOperationId\" IS NOT NULL");
        });

        modelBuilder.Entity<SaleRefundLine>(entity =>
        {
            entity.ToTable("SaleRefundLines");
            entity.HasKey(l => l.Id);

            entity.Property(l => l.Amount).HasPrecision(18, 4);
        });

        modelBuilder.Entity<SaleRefundPayment>(entity =>
        {
            entity.ToTable("SaleRefundPayments");
            entity.HasKey(p => p.Id);

            entity.Property(p => p.Amount).HasPrecision(18, 4);
        });

        modelBuilder.Entity<PosCartDraft>(entity =>
        {
            entity.ToTable("PosCartDrafts");
            entity.HasKey(d => d.Id);

            entity.Property(d => d.OwnerUsername)
                .IsRequired()
                .HasMaxLength(64);
            entity.Property(d => d.CashPoint).IsRequired().HasMaxLength(BusinessOperationalSettings.MaxCashPointNameLength);
            entity.Property(d => d.Label).HasMaxLength(120);
            entity.Property(d => d.DiscountValue).HasPrecision(18, 4);

            entity.HasOne(d => d.Business)
                .WithMany()
                .HasForeignKey(d => d.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(d => d.Branch)
                .WithMany()
                .HasForeignKey(d => d.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasMany(d => d.Lines)
                .WithOne()
                .HasForeignKey(l => l.PosCartDraftId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(d => new { d.BusinessId, d.BranchId, d.OwnerUserId, d.CashPoint })
                .IsUnique()
                .HasDatabaseName("IX_PosCartDrafts_ActivePerOperatorAndPoint")
                .HasFilter("\"Status\" = 0");

            entity.HasIndex(d => new { d.BusinessId, d.ClientOperationId })
                .IsUnique()
                .HasDatabaseName("IX_PosCartDrafts_BusinessId_ClientOperationId");

            entity.HasIndex(d => new { d.BusinessId, d.BranchId, d.Status, d.UpdatedAtUtc });
        });

        modelBuilder.Entity<PosCartDraftLine>(entity =>
        {
            entity.ToTable("PosCartDraftLines");
            entity.HasKey(l => l.Id);

            entity.Property(l => l.ProductName)
                .IsRequired()
                .HasMaxLength(120);
            entity.Property(l => l.Notes).HasMaxLength(500);
            entity.Property(l => l.SelectedOptionsSummary).HasMaxLength(500);
            entity.Property(l => l.Price).HasPrecision(18, 4);
            entity.Property(l => l.DiscountValue).HasPrecision(18, 4);

            entity.HasIndex(l => new { l.PosCartDraftId, l.LineIndex });
        });

        modelBuilder.Entity<Order>(entity =>
        {
            entity.ToTable("Orders");
            entity.HasKey(o => o.Id);

            entity.Property(o => o.PayloadHash).IsRequired().HasMaxLength(64);
            entity.Property(o => o.Reference).IsRequired().HasMaxLength(Order.MaxReferenceLength);
            entity.Property(o => o.Notes).HasMaxLength(Order.MaxNotesLength);
            entity.Property(o => o.TakenByUsername).IsRequired().HasMaxLength(64);
            entity.Property(o => o.Total).HasPrecision(18, 4);
            entity.Ignore(o => o.Status);

            entity.HasOne(o => o.Business)
                .WithMany()
                .HasForeignKey(o => o.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(o => o.Branch)
                .WithMany()
                .HasForeignKey(o => o.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasMany(o => o.Lines)
                .WithOne()
                .HasForeignKey(l => l.OrderId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(o => new { o.BusinessId, o.ClientOrderId })
                .IsUnique()
                .HasDatabaseName("IX_Orders_BusinessId_ClientOrderId");

            entity.HasIndex(o => new { o.BusinessId, o.BranchId, o.ReceivedAtUtc });
            entity.HasIndex(o => new { o.BranchId, o.PromisedAtUtc }).HasFilter("\"PromisedAtUtc\" IS NOT NULL");
            entity.HasIndex(o => new { o.BranchId, o.BusinessDay, o.Number }).IsUnique();
            entity.HasIndex(o => o.BranchId).HasFilter("\"StockSettledAtUtc\" IS NULL").HasDatabaseName("IX_Orders_PendingStock");
            // Not a foreign key: the workspace replaces the rows of a sale when it is edited.
            entity.HasIndex(o => o.SaleId);

            entity.HasOne<TableAccount>()
                .WithMany()
                .HasForeignKey(o => o.AccountId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TableAccount>(entity =>
        {
            entity.ToTable("TableAccounts");
            entity.HasKey(a => a.Id);

            entity.Property(a => a.Name).IsRequired().HasMaxLength(Order.MaxReferenceLength);
            entity.Property(a => a.NameKey).IsRequired().HasMaxLength(Order.MaxReferenceLength);
            entity.Property(a => a.WaiterUsername).IsRequired().HasMaxLength(64);
            entity.Property(a => a.Phone).HasMaxLength(Customer.MaxPhoneLength);
            entity.Property(a => a.Address).HasMaxLength(Customer.MaxAddressLength);
            entity.Property(a => a.AddressNotes).HasMaxLength(Customer.MaxAddressLength);
            entity.Property(a => a.Zone).HasMaxLength(Order.MaxReferenceLength);
            entity.Property(a => a.Courier).HasMaxLength(Order.MaxReferenceLength);
            entity.Property(a => a.PaysWith).HasPrecision(18, 4);
            entity.Property(a => a.DiscountValue).HasPrecision(18, 4);
            // The accounts stored before there were deliveries are all of the dining room.
            entity.Property(a => a.Channel).HasDefaultValue(SalesChannel.Salon).HasSentinel(SalesChannel.Salon);

            entity.HasOne<Customer>()
                .WithMany()
                .HasForeignKey(a => a.CustomerId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne<Business>()
                .WithMany()
                .HasForeignKey(a => a.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne<Branch>()
                .WithMany()
                .HasForeignKey(a => a.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(a => new { a.BranchId, a.NameKey }).IsUnique().HasFilter("\"ClosedAtUtc\" IS NULL");
            entity.HasIndex(a => new { a.BusinessId, a.BranchId, a.ClosedAtUtc });
        });

        modelBuilder.Entity<Customer>(entity =>
        {
            entity.ToTable("Customers");
            entity.HasKey(c => c.Id);

            entity.Property(c => c.Name).IsRequired().HasMaxLength(Customer.MaxNameLength);
            entity.Property(c => c.Phone).IsRequired().HasMaxLength(Customer.MaxPhoneLength);
            entity.Property(c => c.PhoneKey).IsRequired().HasMaxLength(10);
            entity.Property(c => c.Address).HasMaxLength(Customer.MaxAddressLength);
            entity.Property(c => c.AddressNotes).HasMaxLength(Customer.MaxAddressLength);
            entity.Property(c => c.Zone).HasMaxLength(Order.MaxReferenceLength);

            entity.HasOne<Business>()
                .WithMany()
                .HasForeignKey(c => c.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(c => new { c.BusinessId, c.PhoneKey }).IsUnique();
        });

        modelBuilder.Entity<ArcaAccessTicket>(entity =>
        {
            entity.ToTable("ArcaAccessTickets");
            entity.HasKey(t => t.Environment);
            entity.Property(t => t.Environment).ValueGeneratedNever();
        });

        modelBuilder.Entity<WorkspaceBackup>(entity =>
        {
            entity.ToTable("WorkspaceBackups");
            entity.HasKey(b => b.Id);
            entity.Property(b => b.CreatedBy).IsRequired().HasMaxLength(64);
            entity.Property(b => b.MaxIdsJson).IsRequired();
            entity.HasOne<Business>()
                .WithMany()
                .HasForeignKey(b => b.BusinessId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(b => new { b.BusinessId, b.CreatedAtUtc });
        });

        modelBuilder.Entity<Expense>(entity =>
        {
            entity.ToTable("Expenses");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Category).IsRequired().HasMaxLength(60);
            entity.Property(e => e.Description).HasMaxLength(Expense.MaxDescriptionLength);
            entity.Property(e => e.Amount).HasPrecision(18, 2);
            entity.Property(e => e.Username).IsRequired().HasMaxLength(64);
            entity.Property(e => e.RemovedBy).HasMaxLength(64);

            entity.HasOne<Business>()
                .WithMany()
                .HasForeignKey(e => e.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Branch>()
                .WithMany()
                .HasForeignKey(e => e.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => new { e.BusinessId, e.ClientOperationId }).IsUnique();
            entity.HasIndex(e => new { e.BranchId, e.Day });
        });

        // The recipe and its ingredient may be deleted later, so it keeps the name without foreign keys.
        modelBuilder.Entity<ProductionOrder>(entity =>
        {
            entity.ToTable("ProductionOrders");
            entity.HasKey(o => o.Id);

            entity.Property(o => o.Name).IsRequired().HasMaxLength(120);
            entity.Property(o => o.Quantity).HasPrecision(18, 4);
            entity.Property(o => o.Obtained).HasPrecision(18, 4);
            entity.Property(o => o.Cost).HasPrecision(18, 4);
            entity.Property(o => o.Notes).HasMaxLength(ProductionOrder.MaxNotesLength);
            entity.Property(o => o.Username).IsRequired().HasMaxLength(64);
            entity.Property(o => o.FinishedBy).HasMaxLength(64);

            entity.HasOne<Business>()
                .WithMany()
                .HasForeignKey(o => o.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne<Branch>()
                .WithMany()
                .HasForeignKey(o => o.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(o => new { o.BusinessId, o.ClientOperationId }).IsUnique();
        });

        modelBuilder.Entity<AccountPayment>(entity =>
        {
            entity.ToTable("AccountPayments");
            entity.HasKey(p => p.Id);

            entity.Property(p => p.Amount).HasPrecision(18, 4);
            entity.Property(p => p.ReceivedAmount).HasPrecision(18, 4);
            entity.Property(p => p.TipAmount).HasPrecision(18, 4);
            entity.Property(p => p.Username).IsRequired().HasMaxLength(64);

            entity.HasOne<Business>()
                .WithMany()
                .HasForeignKey(p => p.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne<Branch>()
                .WithMany()
                .HasForeignKey(p => p.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne<CashRegister>()
                .WithMany()
                .HasForeignKey(p => p.CashRegisterId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne<Sale>()
                .WithMany()
                .HasForeignKey(p => p.SaleId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(p => new { p.BusinessId, p.ClientOperationId, p.PaymentMethod }).IsUnique();
        });

        // The product may be deleted later, so the line keeps its name and price without a foreign key.
        modelBuilder.Entity<OrderLine>(entity =>
        {
            entity.ToTable("OrderLines");
            entity.HasKey(l => l.Id);

            entity.Property(l => l.ProductName).IsRequired().HasMaxLength(120);
            entity.Property(l => l.UnitPrice).HasPrecision(18, 4);
            entity.Property(l => l.Notes).HasMaxLength(Order.MaxNotesLength);
            entity.Property(l => l.RemovalReason).HasMaxLength(Order.MaxNotesLength);
            entity.Property(l => l.PreparationArea).HasMaxLength(BusinessOperationalSettings.MaxPreparationAreaNameLength);
        });

        modelBuilder.Entity<BusinessSubscription>(entity =>
        {
            entity.ToTable("BusinessSubscriptions");
            entity.HasKey(s => s.Id);

            entity.Property(s => s.Provider)
                .IsRequired()
                .HasMaxLength(32)
                .HasDefaultValue("mercadopago");
            entity.Property(s => s.AmountArs).HasPrecision(18, 2);
            entity.Property(s => s.CreditArs).HasPrecision(18, 2);
            entity.Property(s => s.Currency)
                .IsRequired()
                .HasMaxLength(8)
                .HasDefaultValue("ARS");
            entity.Property(s => s.ExternalReference)
                .IsRequired()
                .HasMaxLength(128);
            entity.Property(s => s.ProviderPreapprovalId).HasMaxLength(128);
            entity.Property(s => s.ProviderPayerEmail).HasMaxLength(254);
            entity.Property(s => s.CheckoutUrl).HasMaxLength(1024);
            entity.Property(s => s.ProviderRawStatus).HasMaxLength(64);
            entity.Property(s => s.CreatedAtUtc).IsRequired();
            entity.Property(s => s.UpdatedAtUtc).IsRequired();

            entity.HasOne(s => s.Business)
                .WithMany()
                .HasForeignKey(s => s.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(s => s.ExternalReference)
                .IsUnique();

            entity.HasIndex(s => s.ProviderPreapprovalId)
                .IsUnique()
                .HasFilter("\"ProviderPreapprovalId\" IS NOT NULL");

            entity.HasIndex(s => new { s.BusinessId, s.CreatedAtUtc });
        });

        modelBuilder.Entity<BillingWebhookEvent>(entity =>
        {
            entity.ToTable("BillingWebhookEvents");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Provider)
                .IsRequired()
                .HasMaxLength(32)
                .HasDefaultValue("mercadopago");
            entity.Property(e => e.DeduplicationKey)
                .IsRequired()
                .HasMaxLength(192);
            entity.Property(e => e.EventType)
                .IsRequired()
                .HasMaxLength(64);
            entity.Property(e => e.Action).HasMaxLength(64);
            entity.Property(e => e.ResourceId)
                .IsRequired()
                .HasMaxLength(128);
            entity.Property(e => e.RequestId).HasMaxLength(128);
            entity.Property(e => e.Detail).HasMaxLength(500);
            entity.Property(e => e.ReceivedAtUtc).IsRequired();

            entity.HasIndex(e => e.DeduplicationKey)
                .IsUnique();

            entity.HasIndex(e => new { e.ResourceId, e.ReceivedAtUtc });
        });

        modelBuilder.Entity<FiscalDocument>(entity =>
        {
            entity.ToTable("FiscalDocuments");
            entity.HasKey(d => d.Id);

            entity.Property(d => d.CustomerDocNumber)
                .IsRequired()
                .HasMaxLength(20);
            entity.Property(d => d.CustomerName)
                .IsRequired()
                .HasMaxLength(140);
            entity.Property(d => d.NetAmount).HasPrecision(18, 2);
            entity.Property(d => d.VatAmount).HasPrecision(18, 2);
            entity.Property(d => d.TotalAmount).HasPrecision(18, 2);
            entity.Property(d => d.CustomerVatCondition).HasDefaultValue(CustomerVatCondition.ConsumidorFinal).HasSentinel(CustomerVatCondition.ConsumidorFinal);
            entity.Property(d => d.Cae).HasMaxLength(32);
            entity.Property(d => d.ArcaQrUrl).HasMaxLength(1024);
            entity.Property(d => d.ErrorMessage).HasMaxLength(500);
            entity.Property(d => d.RequestedByUsername).HasMaxLength(64);

            entity.HasOne(d => d.Business)
                .WithMany()
                .HasForeignKey(d => d.BusinessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(d => d.Branch)
                .WithMany()
                .HasForeignKey(d => d.BranchId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(d => d.Sale)
                .WithMany()
                .HasForeignKey(d => d.SaleId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(d => new { d.BusinessId, d.ClientOperationId })
                .IsUnique()
                .HasDatabaseName("IX_FiscalDocuments_BusinessId_ClientOperationId");

            entity.HasIndex(d => new { d.BusinessId, d.PointOfSale, d.VoucherType, d.VoucherNumber })
                .IsUnique()
                .HasDatabaseName("IX_FiscalDocuments_BusinessId_VoucherNumber")
                .HasFilter("\"VoucherNumber\" IS NOT NULL");

            entity.HasIndex(d => new { d.BusinessId, d.SaleId });
        });

        UseBusinessTimeForOperationalDates(modelBuilder);
    }

    // Moments are Argentine time in memory and UTC in the database. "...Utc" properties are UTC on both sides, and
    // calendar dates (no time of day) must keep their day, so neither is converted.
    private static void UseBusinessTimeForOperationalDates(ModelBuilder modelBuilder)
    {
        var calendarDates = new HashSet<(Type, string)>
        {
            (typeof(Invoice), nameof(Invoice.Date)),
            (typeof(DailySummary), nameof(DailySummary.Date)),
            (typeof(FiscalDocument), nameof(FiscalDocument.CaeExpiresAt))
        };
        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
        {
            if (property.Name.EndsWith("Utc", StringComparison.Ordinal)
                || calendarDates.Contains((property.DeclaringType.ClrType, property.Name))) continue;
            if (property.ClrType == typeof(DateTime) || property.ClrType == typeof(DateTime?))
                property.SetValueConverter(new BusinessTimeConverter());
        }
    }

    private static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private sealed class UtcDateTimeConverter : ValueConverter<DateTime, DateTime>
    {
        public UtcDateTimeConverter()
            : base(
                v => NormalizeToUtc(v),
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc))
        {
        }
    }

    // Entity Framework applies it to nullable properties too and never calls it for null.
    private sealed class BusinessTimeConverter : ValueConverter<DateTime, DateTime>
    {
        public BusinessTimeConverter()
            : base(v => BusinessClock.ToUtc(v), v => BusinessClock.FromUtc(v))
        {
        }
    }

    private sealed class NullableUtcDateTimeConverter : ValueConverter<DateTime?, DateTime?>
    {
        public NullableUtcDateTimeConverter()
            : base(
                v => v.HasValue ? NormalizeToUtc(v.Value) : null,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null)
        {
        }
    }
}
