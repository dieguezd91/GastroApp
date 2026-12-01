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
    private long _simulatedCounter = 1;

    public ArcaHttpClient(
        HttpClient httpClient,
        IOptions<ArcaOptions> options,
        ILogger<ArcaHttpClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<ArcaAuthorizationOutcome> AuthorizeAsync(
        ArcaAuthorizationRequest request,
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
            var simExp = DateTime.UtcNow.Date.AddDays(10);
            var qr = ArcaProtocol.BuildArcaQrUrl(
                request.EmitterCuit,
                request.PointOfSale,
                request.VoucherType,
                simVoucher,
                request.IssueDateUtc,
                request.TotalAmount,
                request.CustomerDocType,
                request.CustomerDocNumber,
                simCae);
            return ArcaAuthorizationOutcome.Authorized(simVoucher, simCae, simExp, qr);
        }

        if (string.IsNullOrWhiteSpace(opts.Token) || string.IsNullOrWhiteSpace(opts.Sign))
        {
            return ArcaAuthorizationOutcome.Deferred(
                "Faltan credenciales WSAA (Fiscal:Arca:Token / Sign); el comprobante quedó en cola pendiente.");
        }

        var endpoint = request.Environment == ArcaEnvironment.Production
            ? opts.WsfeProductionUrl
            : opts.WsfeHomologationUrl;

        try
        {
            var lastEnvelope = ArcaProtocol.BuildFeCompUltimoAutorizadoEnvelope(
                opts.Token, opts.Sign, request.EmitterCuit, request.PointOfSale, (int)request.VoucherType);
            using var lastReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(lastEnvelope, Encoding.UTF8, "text/xml")
            };
            lastReq.Headers.Add("SOAPAction", "\"http://ar.gov.afip.dif.FEV1/FECompUltimoAutorizado\"");
            using var lastResp = await _httpClient.SendAsync(lastReq, cancellationToken).ConfigureAwait(false);
            lastResp.EnsureSuccessStatusCode();
            var lastXml = await lastResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var nextVoucher = ArcaProtocol.ParseFeCompUltimoAutorizadoResponse(lastXml) + 1;

            var caeEnvelope = ArcaProtocol.BuildFeCaeSolicitarEnvelope(request, opts.Token, opts.Sign, nextVoucher);
            using var caeReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(caeEnvelope, Encoding.UTF8, "text/xml")
            };
            caeReq.Headers.Add("SOAPAction", "\"http://ar.gov.afip.dif.FEV1/FECAESolicitar\"");
            using var caeResp = await _httpClient.SendAsync(caeReq, cancellationToken).ConfigureAwait(false);
            caeResp.EnsureSuccessStatusCode();
            var caeXml = await caeResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = ArcaProtocol.ParseFeCaeSolicitarResponse(caeXml);

            if (!parsed.IsAuthorized || string.IsNullOrWhiteSpace(parsed.Cae))
            {
                return ArcaAuthorizationOutcome.Rejected(parsed.ErrorMessage ?? "ARCA rechazó el comprobante.");
            }

            var voucherNo = parsed.VoucherNumber ?? nextVoucher;
            var qrUrl = ArcaProtocol.BuildArcaQrUrl(
                request.EmitterCuit,
                request.PointOfSale,
                request.VoucherType,
                voucherNo,
                request.IssueDateUtc,
                request.TotalAmount,
                request.CustomerDocType,
                request.CustomerDocNumber,
                parsed.Cae);
            return ArcaAuthorizationOutcome.Authorized(voucherNo, parsed.Cae, parsed.CaeExpiresAt, qrUrl);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            _logger.LogWarning(ex, "ARCA WSFE communication failed; deferring voucher for pos {PointOfSale}", request.PointOfSale);
            return ArcaAuthorizationOutcome.Deferred("No se pudo conectar con ARCA; el comprobante quedó en cola para reintento.");
        }
    }
}
