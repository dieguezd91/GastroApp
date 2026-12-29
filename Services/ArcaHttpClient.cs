using System.Text;
using System.Threading;
using GastroApp.Models;
using Microsoft.Extensions.Options;

namespace GastroApp.Services;

public sealed class ArcaHttpClient : IArcaClient
{
    private readonly HttpClient _httpClient;
    private readonly IOptions<ArcaOptions> _options;
    private readonly ILogger<ArcaHttpClient> _logger;
    private readonly IArcaAccess _access;
    private long _simulatedCounter = 1;

    public ArcaHttpClient(
        HttpClient httpClient,
        IOptions<ArcaOptions> options,
        ILogger<ArcaHttpClient> logger,
        IArcaAccess access)
    {
        _access = access;
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<ArcaAuthorizationOutcome> AuthorizeAsync(
        ArcaAuthorizationRequest request,
        Action<long>? sending = null,
        CancellationToken cancellationToken = default)
    {
        var opts = _options.Value;
        if (!opts.Enabled && !opts.UseSimulatedHomologation)
        {
            return ArcaAuthorizationOutcome.Deferred(
                "La facturación electrónica ARCA está deshabilitada en este entorno; el comprobante quedó en cola pendiente.");
        }

        if (opts.UseSimulatedHomologation && !opts.Enabled)
        {
            var simVoucher = Interlocked.Increment(ref _simulatedCounter);
            var simCae = $"79{simVoucher:D12}";
            var simExp = BusinessClock.Today.AddDays(10);
            var qr = ArcaProtocol.BuildArcaQrUrl(
                request.EmitterCuit,
                request.PointOfSale,
                request.VoucherType,
                simVoucher,
                request.IssueDate,
                request.TotalAmount,
                request.CustomerDocType,
                request.CustomerDocNumber,
                simCae);
            return ArcaAuthorizationOutcome.Authorized(simVoucher, simCae, simExp, qr, DateOnly.FromDateTime(request.IssueDate));
        }

        var endpoint = request.Environment == ArcaEnvironment.Production
            ? opts.WsfeProductionUrl
            : opts.WsfeHomologationUrl;

        ArcaAuthorizationOutcome Authorized(long number, string cae, DateTime? expires, DateOnly issuedOn) =>
            ArcaAuthorizationOutcome.Authorized(number, cae, expires, ArcaProtocol.BuildArcaQrUrl(
                request.EmitterCuit, request.PointOfSale, request.VoucherType, number, issuedOn.ToDateTime(TimeOnly.MinValue),
                request.TotalAmount, request.CustomerDocType, request.CustomerDocNumber, cae), issuedOn);

        try
        {
            var ticket = await _access.GetTicketAsync(request.Environment, cancellationToken).ConfigureAwait(false);
            var last = ArcaProtocol.ParseFeCompUltimoAutorizadoResponse(await SendAsync(endpoint, "FECompUltimoAutorizado",
                ArcaProtocol.BuildFeCompUltimoAutorizadoEnvelope(ticket.Token, ticket.Sign, request.EmitterCuit, request.PointOfSale, (int)request.VoucherType),
                cancellationToken).ConfigureAwait(false));

            if (request.SentVoucherNumber is { } sent && sent <= last)
            {
                var stored = ArcaProtocol.ParseFeCompConsultarResponse(await SendAsync(endpoint, "FECompConsultar",
                    ArcaProtocol.BuildFeCompConsultarEnvelope(ticket.Token, ticket.Sign, request.EmitterCuit, request.PointOfSale, (int)request.VoucherType, sent),
                    cancellationToken).ConfigureAwait(false));
                if (stored != null && IsSameVoucher(stored, request))
                    return Authorized(sent, stored.Cae, stored.CaeExpiresAt, stored.IssuedOn ?? DateOnly.FromDateTime(request.IssueDate));
            }
            if (request.OnlyRecover)
                return ArcaAuthorizationOutcome.Rejected(CancelledSaleMessage);

            var next = last + 1;
            sending?.Invoke(next);
            var parsed = ArcaProtocol.ParseFeCaeSolicitarResponse(await SendAsync(endpoint, "FECAESolicitar",
                ArcaProtocol.BuildFeCaeSolicitarEnvelope(request, ticket.Token, ticket.Sign, next), cancellationToken).ConfigureAwait(false));

            if (parsed.IsAuthorized && !string.IsNullOrWhiteSpace(parsed.Cae))
                return Authorized(parsed.VoucherNumber ?? next, parsed.Cae, parsed.CaeExpiresAt, DateOnly.FromDateTime(request.IssueDate));
            var error = parsed.ErrorMessage ?? "ARCA rechazó el comprobante.";
            return parsed.CanRetry ? ArcaAuthorizationOutcome.Deferred(error) : ArcaAuthorizationOutcome.Rejected(error);
        }
        catch (ArcaServiceException ex)
        {
            _logger.LogWarning("ARCA WSFE did not process the voucher for pos {PointOfSale}: {Message}", request.PointOfSale, ex.Message);
            // The usual first obstacle of a new customer: ARCA only names the CUIT.
            var reason = ex.Message.Contains("lista de relaciones", StringComparison.OrdinalIgnoreCase)
                ? $"el CUIT {request.EmitterCuit} todavía no autorizó a este sistema en ARCA. Los pasos están en Configuración, Datos fiscales."
                : ex.Message;
            return ArcaAuthorizationOutcome.Deferred($"El comprobante quedó en cola: {reason}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            _logger.LogWarning(ex, "ARCA WSFE communication failed; deferring voucher for pos {PointOfSale}", request.PointOfSale);
            return ArcaAuthorizationOutcome.Deferred("No se pudo conectar con ARCA; el comprobante quedó en cola para reintento.");
        }
    }

    public const string CancelledSaleMessage = "La venta se anuló antes de facturarse.";

    private static bool IsSameVoucher(ArcaStoredVoucher stored, ArcaAuthorizationRequest request) =>
        stored.Total == request.TotalAmount && stored.DocType == request.CustomerDocType
        && stored.DocNumber.TrimStart('0') == request.CustomerDocNumber.TrimStart('0');

    private async Task<string> SendAsync(string endpoint, string operation, string envelope, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(envelope, Encoding.UTF8, "text/xml") };
        message.Headers.Add("SOAPAction", $"\"http://ar.gov.afip.dif.FEV1/{operation}\"");
        using var response = await _httpClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }
}
