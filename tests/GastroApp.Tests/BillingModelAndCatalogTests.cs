using GastroApp.Data;
using GastroApp.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GastroApp.Tests;

public class BillingModelAndCatalogTests
{
    private static async Task<(SqliteConnection Connection, GastroDbContext Context)> CreateMigratedContextAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<GastroDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        var context = new GastroDbContext(options);
        await context.Database.MigrateAsync();
        return (connection, context);
    }

    [Fact]
    public void BillingPlanCatalog_MatchesCommercialPricingAndAvailability()
    {
        var all = BillingPlanCatalog.GetAll();
        Assert.Equal(3, all.Count);

        var recetas = BillingPlanCatalog.Get(PlanTier.Recetas);
        Assert.Equal("Recetas y Costos", recetas.Name);
        Assert.Equal(6900m, recetas.MonthlyPriceArs);
        Assert.Equal(66000m, recetas.AnnualTotalArs);
        Assert.Equal(5500m, recetas.AnnualMonthlyEquivalentArs);
        Assert.Equal(16800m, recetas.AnnualSavingsArs);
        Assert.True(recetas.IsAvailableForCheckout);

        var local = BillingPlanCatalog.Get(PlanTier.Local);
        Assert.Equal("Local en Marcha", local.Name);
        Assert.Equal(19900m, local.MonthlyPriceArs);
        Assert.Equal(190800m, local.AnnualTotalArs);
        Assert.Equal(15900m, local.AnnualMonthlyEquivalentArs);
        Assert.Equal(48000m, local.AnnualSavingsArs);
        Assert.True(local.IsAvailableForCheckout);

        var salon = BillingPlanCatalog.Get(PlanTier.Salon);
        Assert.Equal("Salón y Producción", salon.Name);
        Assert.Equal(34900m, salon.MonthlyPriceArs);
        Assert.Equal(334800m, salon.AnnualTotalArs);
        Assert.Equal(27900m, salon.AnnualMonthlyEquivalentArs);
        Assert.Equal(84000m, salon.AnnualSavingsArs);
        Assert.False(salon.IsAvailableForCheckout);

        Assert.Equal(19900m, BillingPlanCatalog.GetAmountArs(PlanTier.Local, BillingCycle.Monthly));
        Assert.Equal(190800m, BillingPlanCatalog.GetAmountArs(PlanTier.Local, BillingCycle.Annual));
        Assert.Equal(1, BillingPlanCatalog.GetFrequencyMonths(BillingCycle.Monthly));
        Assert.Equal(12, BillingPlanCatalog.GetFrequencyMonths(BillingCycle.Annual));

        var start = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2027, 1, 1, 15, 0, 0, DateTimeKind.Utc), BillingPlanCatalog.ComputePeriodEndUtc(start, BillingCycle.Monthly));
        Assert.Equal(new DateTime(2027, 12, 1, 15, 0, 0, DateTimeKind.Utc), BillingPlanCatalog.ComputePeriodEndUtc(start, BillingCycle.Annual));
    }

    [Fact]
    public async Task BillingSchema_EnforcesUniqueReferences_FilteredPreapprovalId_AndWebhookIdempotencyKey()
    {
        var (connection, db) = await CreateMigratedContextAsync();
        await using var _ = connection;
        await using var __ = db;

        var business = new Business { Slug = "resto-billing", Name = "Resto Billing" };
        db.Businesses.Add(business);
        await db.SaveChangesAsync();

        // Multiple pending subscriptions with null ProviderPreapprovalId are allowed.
        var sub1 = new BusinessSubscription
        {
            BusinessId = business.Id,
            PlanTier = PlanTier.Local,
            BillingCycle = BillingCycle.Monthly,
            AmountArs = 19900m,
            ExternalReference = "mandil-biz-1-a",
            ProviderPreapprovalId = null
        };
        var sub2 = new BusinessSubscription
        {
            BusinessId = business.Id,
            PlanTier = PlanTier.Local,
            BillingCycle = BillingCycle.Annual,
            AmountArs = 190800m,
            ExternalReference = "mandil-biz-1-b",
            ProviderPreapprovalId = null
        };
        Assert.IsAssignableFrom<ITenantScoped>(sub1);
        db.BusinessSubscriptions.AddRange(sub1, sub2);
        await db.SaveChangesAsync();

        // Duplicate ExternalReference fails at SQL level.
        db.BusinessSubscriptions.Add(new BusinessSubscription
        {
            BusinessId = business.Id,
            PlanTier = PlanTier.Recetas,
            BillingCycle = BillingCycle.Monthly,
            AmountArs = 6900m,
            ExternalReference = "mandil-biz-1-a"
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // Non-null ProviderPreapprovalId is unique across subscriptions.
        db.BusinessSubscriptions.Add(new BusinessSubscription
        {
            BusinessId = business.Id,
            PlanTier = PlanTier.Local,
            BillingCycle = BillingCycle.Monthly,
            AmountArs = 19900m,
            ExternalReference = "mandil-biz-1-c",
            ProviderPreapprovalId = "preapp-123"
        });
        await db.SaveChangesAsync();

        db.BusinessSubscriptions.Add(new BusinessSubscription
        {
            BusinessId = business.Id,
            PlanTier = PlanTier.Local,
            BillingCycle = BillingCycle.Monthly,
            AmountArs = 19900m,
            ExternalReference = "mandil-biz-1-d",
            ProviderPreapprovalId = "preapp-123"
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // Deleting a business with subscriptions is blocked by DeleteBehavior.Restrict.
        var trackedBiz = await db.Businesses.SingleAsync(b => b.Id == business.Id);
        db.Businesses.Remove(trackedBiz);
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // Webhook deduplication key is unique.
        db.BillingWebhookEvents.Add(new BillingWebhookEvent
        {
            DeduplicationKey = "mp:evt:999",
            EventType = "subscription_preapproval",
            ResourceId = "preapp-123"
        });
        await db.SaveChangesAsync();

        db.BillingWebhookEvents.Add(new BillingWebhookEvent
        {
            DeduplicationKey = "mp:evt:999",
            EventType = "subscription_preapproval",
            ResourceId = "preapp-123"
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}
