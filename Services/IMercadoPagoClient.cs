namespace GastroApp.Services;

public sealed record MercadoPagoCreatePreapprovalRequest(
    string Reason,
    string ExternalReference,
    string PayerEmail,
    decimal TransactionAmount,
    string CurrencyId,
    int Frequency,
    string FrequencyType,
    string BackUrl,
    string IdempotencyKey,
    DateTime? StartDateUtc = null);

public sealed record MercadoPagoPreapprovalResult(
    string Id,
    string Status,
    string InitPoint,
    DateTime? NextPaymentDateUtc,
    DateTime? LastModifiedUtc);

public sealed record MercadoPagoPreapprovalSnapshot(
    string Id,
    string Status,
    string? ExternalReference,
    string? PayerEmail,
    decimal? TransactionAmount,
    string? CurrencyId,
    DateTime? NextPaymentDateUtc,
    DateTime? LastModifiedUtc,
    decimal? LastChargedAmount = null,
    DateTime? LastChargedAtUtc = null);

public sealed record MercadoPagoAuthorizedPaymentSnapshot(
    string Id,
    string PreapprovalId,
    string Status,
    string? PaymentStatus,
    decimal? TransactionAmount,
    DateTime? LastModifiedUtc);

/// <summary>HTTP client abstraction for Mercado Pago Preapproval subscriptions API.</summary>
public interface IMercadoPagoClient
{
    Task<MercadoPagoPreapprovalResult> CreatePreapprovalAsync(
        MercadoPagoCreatePreapprovalRequest request,
        CancellationToken cancellationToken = default);

    Task<MercadoPagoPreapprovalSnapshot?> GetPreapprovalAsync(
        string preapprovalId,
        CancellationToken cancellationToken = default);

    Task<MercadoPagoAuthorizedPaymentSnapshot?> GetAuthorizedPaymentAsync(
        string authorizedPaymentId,
        CancellationToken cancellationToken = default);

    Task CancelPreapprovalAsync(
        string preapprovalId,
        CancellationToken cancellationToken = default);
}
