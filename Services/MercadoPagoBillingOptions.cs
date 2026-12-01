namespace GastroApp.Services;

/// <summary>Configuration options for Mercado Pago recurring Preapproval billing.</summary>
public sealed class MercadoPagoBillingOptions
{
    public const string SectionName = "Billing:MercadoPago";

    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "https://api.mercadopago.com";
    public string AccessToken { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = string.Empty;
    public string AppBaseUrl { get; set; } = string.Empty;
    public int WebhookTimestampToleranceSeconds { get; set; } = 300;
    public string SupportContactUrl { get; set; } = "https://mandilapp.com/#planes";

    public bool IsConfiguredForCheckout =>
        Enabled &&
        !string.IsNullOrWhiteSpace(AccessToken) &&
        !string.IsNullOrWhiteSpace(AppBaseUrl);

    public bool IsConfiguredForWebhook =>
        Enabled &&
        !string.IsNullOrWhiteSpace(AccessToken) &&
        !string.IsNullOrWhiteSpace(WebhookSecret);
}
