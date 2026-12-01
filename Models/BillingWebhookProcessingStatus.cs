namespace GastroApp.Models;

/// <summary>Processing state for an inbound billing provider webhook notification.</summary>
public enum BillingWebhookProcessingStatus
{
    Received = 0,
    Processed = 1,
    Ignored = 2,
    Failed = 3
}
