using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GastroApp.Services;

/// <summary>HttpClient implementation of <see cref="IMercadoPagoClient"/> targeting Mercado Pago's REST API.</summary>
public sealed class MercadoPagoHttpClient : IMercadoPagoClient
{
    private readonly HttpClient _httpClient;
    private readonly IOptions<MercadoPagoBillingOptions> _options;
    private readonly ILogger<MercadoPagoHttpClient> _logger;

    public MercadoPagoHttpClient(
        HttpClient httpClient,
        IOptions<MercadoPagoBillingOptions> options,
        ILogger<MercadoPagoHttpClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<MercadoPagoPreapprovalResult> CreatePreapprovalAsync(
        MercadoPagoCreatePreapprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        var opts = _options.Value;
        EnsureAccessToken(opts);

        var payload = new
        {
            reason = request.Reason,
            external_reference = request.ExternalReference,
            payer_email = request.PayerEmail,
            auto_recurring = BuildAutoRecurring(request),
            back_url = request.BackUrl,
            status = "pending"
        };

        using var httpRequest = BuildRequest(HttpMethod.Post, "/preapproval", opts, payload, request.IdempotencyKey);
        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Mercado Pago CreatePreapproval failed with HTTP {StatusCode} for ref {ExternalReference}.",
                (int)response.StatusCode,
                request.ExternalReference);
            throw new InvalidOperationException("No pudimos iniciar el checkout en Mercado Pago. Intentá nuevamente.");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var id = GetString(root, "id");
        var status = GetString(root, "status") ?? "pending";
        var initPoint = GetString(root, "init_point") ?? GetString(root, "sandbox_init_point");

        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(initPoint))
        {
            throw new InvalidOperationException("Mercado Pago devolvió una respuesta incompleta al iniciar la suscripción.");
        }

        return new MercadoPagoPreapprovalResult(
            id,
            status,
            initPoint,
            GetUtcDate(root, "next_payment_date"),
            GetUtcDate(root, "last_modified"));
    }

    public async Task<MercadoPagoPreapprovalSnapshot?> GetPreapprovalAsync(
        string preapprovalId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(preapprovalId))
        {
            return null;
        }

        var opts = _options.Value;
        EnsureAccessToken(opts);

        using var httpRequest = BuildRequest(
            HttpMethod.Get,
            $"/preapproval/{Uri.EscapeDataString(preapprovalId.Trim())}",
            opts);
        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Mercado Pago GetPreapproval failed with HTTP {StatusCode} for preapproval {PreapprovalId}.",
                (int)response.StatusCode,
                preapprovalId);
            throw new HttpRequestException($"Mercado Pago returned {(int)response.StatusCode}.", null, response.StatusCode);
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var id = GetString(root, "id") ?? preapprovalId.Trim();
        var status = GetString(root, "status") ?? string.Empty;
        var externalReference = GetString(root, "external_reference");
        var payerEmail = GetString(root, "payer_email");

        decimal? amount = null;
        string? currencyId = null;
        if (root.TryGetProperty("auto_recurring", out var recurring) && recurring.ValueKind == JsonValueKind.Object)
        {
            amount = GetDecimal(recurring, "transaction_amount");
            currencyId = GetString(recurring, "currency_id");
        }

        decimal? lastChargedAmount = null;
        DateTime? lastChargedAtUtc = null;
        if (root.TryGetProperty("summarized", out var summarized) && summarized.ValueKind == JsonValueKind.Object)
        {
            lastChargedAmount = GetDecimal(summarized, "last_charged_amount");
            lastChargedAtUtc = GetUtcDate(summarized, "last_charged_date");
        }

        return new MercadoPagoPreapprovalSnapshot(
            id,
            status,
            externalReference,
            payerEmail,
            amount,
            currencyId,
            GetUtcDate(root, "next_payment_date"),
            GetUtcDate(root, "last_modified"),
            lastChargedAmount,
            lastChargedAtUtc);
    }

    public async Task<MercadoPagoAuthorizedPaymentSnapshot?> GetAuthorizedPaymentAsync(
        string authorizedPaymentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(authorizedPaymentId))
        {
            return null;
        }

        var opts = _options.Value;
        EnsureAccessToken(opts);

        using var httpRequest = BuildRequest(
            HttpMethod.Get,
            $"/authorized_payments/{Uri.EscapeDataString(authorizedPaymentId.Trim())}",
            opts);
        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Mercado Pago GetAuthorizedPayment failed with HTTP {StatusCode} for payment {AuthorizedPaymentId}.",
                (int)response.StatusCode,
                authorizedPaymentId);
            throw new HttpRequestException($"Mercado Pago returned {(int)response.StatusCode}.", null, response.StatusCode);
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var id = GetString(root, "id") ?? authorizedPaymentId.Trim();
        var preapprovalId = GetString(root, "preapproval_id") ?? string.Empty;
        var status = GetString(root, "status") ?? string.Empty;
        var amount = GetDecimal(root, "transaction_amount");

        string? paymentStatus = null;
        if (root.TryGetProperty("payment", out var paymentObj) && paymentObj.ValueKind == JsonValueKind.Object)
        {
            paymentStatus = GetString(paymentObj, "status");
        }

        return new MercadoPagoAuthorizedPaymentSnapshot(
            id,
            preapprovalId,
            status,
            paymentStatus,
            amount,
            GetUtcDate(root, "last_modified"));
    }

    public async Task CancelPreapprovalAsync(
        string preapprovalId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(preapprovalId))
        {
            return;
        }

        var opts = _options.Value;
        EnsureAccessToken(opts);

        using var httpRequest = BuildRequest(
            HttpMethod.Put,
            $"/preapproval/{Uri.EscapeDataString(preapprovalId.Trim())}",
            opts,
            new { status = "cancelled" });
        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Mercado Pago CancelPreapproval failed with HTTP {StatusCode} for preapproval {PreapprovalId}.",
                (int)response.StatusCode,
                preapprovalId);
            throw new InvalidOperationException("No pudimos cancelar la suscripción en Mercado Pago. Intentá nuevamente.");
        }
    }

    private static Dictionary<string, object> BuildAutoRecurring(MercadoPagoCreatePreapprovalRequest request)
    {
        var autoRecurring = new Dictionary<string, object>
        {
            ["frequency"] = request.Frequency,
            ["frequency_type"] = request.FrequencyType,
            ["transaction_amount"] = request.TransactionAmount,
            ["currency_id"] = request.CurrencyId
        };

        // Omitted (not null) when absent: Mercado Pago then charges as soon as the payer authorizes.
        if (request.StartDateUtc is { } startDateUtc)
        {
            autoRecurring["start_date"] = DateTime.SpecifyKind(startDateUtc, DateTimeKind.Utc)
                .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        }

        return autoRecurring;
    }

    private static HttpRequestMessage BuildRequest(
        HttpMethod method,
        string relativePath,
        MercadoPagoBillingOptions opts,
        object? jsonPayload = null,
        string? idempotencyKey = null)
    {
        var baseUrl = string.IsNullOrWhiteSpace(opts.BaseUrl)
            ? "https://api.mercadopago.com"
            : opts.BaseUrl.TrimEnd('/');

        var request = new HttpRequestMessage(method, $"{baseUrl}{relativePath}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.AccessToken.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("X-Idempotency-Key", idempotencyKey);
        }

        if (jsonPayload != null)
        {
            var json = JsonSerializer.Serialize(jsonPayload);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static void EnsureAccessToken(MercadoPagoBillingOptions opts)
    {
        if (string.IsNullOrWhiteSpace(opts.AccessToken))
        {
            throw new InvalidOperationException("Falta configurar el AccessToken de Mercado Pago.");
        }
    }

    private static string? GetString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }

    private static decimal? GetDecimal(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var dec))
        {
            return dec;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            decimal.TryParse(prop.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static DateTime? GetUtcDate(JsonElement obj, string propertyName)
    {
        var raw = GetString(obj, propertyName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.UtcDateTime
            : null;
    }
}
