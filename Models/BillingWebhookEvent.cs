namespace GastroApp.Models;

/// <summary>Idempotency and audit record for inbound billing provider webhook notifications.</summary>
public class BillingWebhookEvent
{
    public int Id { get; set; }
    public string Provider { get; set; } = "mercadopago";
    public string DeduplicationKey { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string? Action { get; set; }
    public string ResourceId { get; set; } = string.Empty;
    public string? RequestId { get; set; }
    public int? BusinessId { get; set; }

    public BillingWebhookProcessingStatus Status { get; set; } = BillingWebhookProcessingStatus.Received;
    public string? Detail { get; set; }

    public DateTime ReceivedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ProcessedAtUtc { get; set; }
}
