namespace GastroApp.Models;

/// <summary>Tracks a recurring subscription attempt or active billing agreement for a business tenant.</summary>
public class BusinessSubscription : ITenantScoped
{
    public int Id { get; set; }
    public int BusinessId { get; set; }
    public Business? Business { get; set; }

    public string Provider { get; set; } = "mercadopago";
    public PlanTier PlanTier { get; set; }
    public BillingCycle BillingCycle { get; set; }
    public decimal AmountArs { get; set; }
    public string Currency { get; set; } = "ARS";

    public string ExternalReference { get; set; } = string.Empty;
    public string? ProviderPreapprovalId { get; set; }
    public string? ProviderPayerEmail { get; set; }
    public string? CheckoutUrl { get; set; }

    public BillingSubscriptionState State { get; set; } = BillingSubscriptionState.Pending;
    public string? ProviderRawStatus { get; set; }

    /// <summary>When the provider was asked to start charging; null when it charges on authorization.</summary>
    public DateTime? FirstDebitAtUtc { get; set; }

    /// <summary>Unused money from the replaced plan that pays for the time before <see cref="FirstDebitAtUtc"/>.</summary>
    public decimal CreditArs { get; set; }

    public DateTime? NextPaymentDateUtc { get; set; }
    public DateTime? CurrentPeriodEndsAtUtc { get; set; }
    public DateTime? ProviderLastModifiedUtc { get; set; }

    public int? CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CancelledAtUtc { get; set; }
}
