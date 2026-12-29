using GastroApp.Models;

namespace GastroApp.Services;

public enum ArcaAuthorizationResultKind
{
    Authorized = 0,
    Deferred = 1,
    Rejected = 2
}

public sealed record ArcaAuthorizationRequest(
    string EmitterCuit,
    int PointOfSale,
    FiscalVoucherType VoucherType,
    ArcaEnvironment Environment,
    DateTime IssueDate,
    int CustomerDocType,
    string CustomerDocNumber,
    decimal NetAmount,
    decimal VatAmount,
    decimal TotalAmount,
    FiscalVoucherType? AssociatedVoucherType = null,
    int? AssociatedPointOfSale = null,
    long? AssociatedVoucherNumber = null,
    // One entry per alícuota for A/B vouchers; null keeps the legacy single 21 % line built from the totals.
    IReadOnlyList<FiscalVatLine>? VatLines = null,
    CustomerVatCondition CustomerVatCondition = CustomerVatCondition.ConsumidorFinal,
    // The number of an earlier attempt without an answer: it is looked up before sending again.
    long? SentVoucherNumber = null,
    // The sale was cancelled meanwhile: only find out if the earlier attempt was authorized.
    bool OnlyRecover = false);

public sealed record ArcaAuthorizationOutcome(
    ArcaAuthorizationResultKind Kind,
    long? VoucherNumber,
    string? Cae,
    DateTime? CaeExpiresAt,
    string? ArcaQrUrl,
    string? ErrorMessage,
    DateOnly? IssuedOn = null)
{
    public static ArcaAuthorizationOutcome Authorized(long voucherNumber, string cae, DateTime? caeExpiresAt, string? qrUrl, DateOnly? issuedOn = null)
        => new(ArcaAuthorizationResultKind.Authorized, voucherNumber, cae, caeExpiresAt, qrUrl, null, issuedOn);

    public static ArcaAuthorizationOutcome Deferred(string errorMessage)
        => new(ArcaAuthorizationResultKind.Deferred, null, null, null, null, errorMessage);

    public static ArcaAuthorizationOutcome Rejected(string errorMessage)
        => new(ArcaAuthorizationResultKind.Rejected, null, null, null, null, errorMessage);
}

public interface IArcaClient
{
    /// <param name="sending">Called with the number about to be sent. If it throws, nothing is sent.</param>
    Task<ArcaAuthorizationOutcome> AuthorizeAsync(
        ArcaAuthorizationRequest request,
        Action<long>? sending = null,
        CancellationToken cancellationToken = default);
}
