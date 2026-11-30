namespace GastroApp.Models;

/// <summary>Lifecycle state of a tenant business subscription.</summary>
public enum SubscriptionStatus
{
    Trial = 0,
    Active = 1,
    PastDue = 2,
    Suspended = 3
}
