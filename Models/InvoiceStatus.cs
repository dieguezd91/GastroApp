namespace GastroApp.Models;

/// <summary>Lifecycle status of a purchase invoice. Active = 0 preserves legacy JSON compatibility.</summary>
public enum InvoiceStatus
{
    Active = 0,
    Cancelled = 1
}
