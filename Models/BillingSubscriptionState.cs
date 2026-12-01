namespace GastroApp.Models;

/// <summary>Lifecycle state of a tenant's external billing subscription record.</summary>
public enum BillingSubscriptionState
{
    Pending = 0,
    Authorized = 1,
    Paused = 2,
    Cancelled = 3,
    PaymentFailed = 4,
    Superseded = 5
}
