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
    DateTime IssueDateUtc,
    int CustomerDocType,
    string CustomerDocNumber,
    decimal NetAmount,
    decimal VatAmount,
    decimal TotalAmount,
    FiscalVoucherType? AssociatedVoucherType = null,
    int? AssociatedPointOfSale = null,
    long? AssociatedVoucherNumber = null,
    // One entry per alícuota for A/B vouchers; null keeps the legacy single 21 % line built from the totals.
    IReadOnlyList<FiscalVatLine>? VatLines = null);

public sealed record ArcaAuthorizationOutcome(
    ArcaAuthorizationResultKind Kind,
    long? VoucherNumber,
    string? Cae,
    DateTime? CaeExpiresAt,
    string? ArcaQrUrl,
    string? ErrorMessage)
{
    public static ArcaAuthorizationOutcome Authorized(long voucherNumber, string cae, DateTime? caeExpiresAt, string? qrUrl)
        => new(ArcaAuthorizationResultKind.Authorized, voucherNumber, cae, caeExpiresAt, qrUrl, null);

    public static ArcaAuthorizationOutcome Deferred(string errorMessage)
        => new(ArcaAuthorizationResultKind.Deferred, null, null, null, null, errorMessage);

    public static ArcaAuthorizationOutcome Rejected(string errorMessage)
        => new(ArcaAuthorizationResultKind.Rejected, null, null, null, null, errorMessage);
}

public interface IArcaClient
{
    Task<ArcaAuthorizationOutcome> AuthorizeAsync(
        ArcaAuthorizationRequest request,
        CancellationToken cancellationToken = default);
}
