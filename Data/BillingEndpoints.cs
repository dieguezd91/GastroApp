using System.Text;
using System.Text.Json;
using GastroApp.Services;

namespace GastroApp.Data;

/// <summary>HTTP webhook endpoints for external billing providers.</summary>
public static class BillingEndpoints
{
    private const int MaxWebhookBodyBytes = 64 * 1024;

    public static IEndpointRouteBuilder MapBillingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/billing/webhooks/mercadopago", HandleMercadoPagoWebhookAsync);
        return endpoints;
    }

    public static async Task<IResult> HandleMercadoPagoWebhookAsync(
        HttpContext httpContext,
        BillingSubscriptionService billingService,
        CancellationToken cancellationToken)
    {
        var rawBody = await ReadBoundedBodyAsync(httpContext.Request.Body, MaxWebhookBodyBytes, cancellationToken)
            .ConfigureAwait(false);

        if (rawBody is null)
        {
            return Results.BadRequest(new { error = "Cuerpo de notificación demasiado grande." });
        }

        string? notificationId = null;
        string? eventType = null;
        string? action = null;
        string? resourceId = null;

        if (!string.IsNullOrWhiteSpace(rawBody))
        {
            try
            {
                using var doc = JsonDocument.Parse(rawBody);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    notificationId = ReadJsonScalar(root, "id");
                    eventType = ReadJsonScalar(root, "type") ?? ReadJsonScalar(root, "topic");
                    action = ReadJsonScalar(root, "action");
                    if (root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object)
                    {
                        resourceId = ReadJsonScalar(dataProp, "id");
                    }
                    resourceId ??= ReadJsonScalar(root, "resource");
                }
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "JSON inválido." });
            }
        }

        eventType ??= GetQueryValue(httpContext.Request, "type") ?? GetQueryValue(httpContext.Request, "topic");
        resourceId ??= GetQueryValue(httpContext.Request, "data.id") ?? GetQueryValue(httpContext.Request, "id");

        var xSignature = httpContext.Request.Headers["x-signature"].FirstOrDefault();
        var xRequestId = httpContext.Request.Headers["x-request-id"].FirstOrDefault();

        var result = await billingService.ProcessMercadoPagoWebhookAsync(
            new MercadoPagoWebhookRequest(
                notificationId,
                eventType,
                action,
                resourceId,
                xSignature,
                xRequestId),
            cancellationToken).ConfigureAwait(false);

        return result.Outcome switch
        {
            BillingWebhookOutcome.Processed => Results.Ok(new { status = "processed", message = result.Message }),
            BillingWebhookOutcome.Duplicate => Results.Ok(new { status = "duplicate", message = result.Message }),
            BillingWebhookOutcome.Ignored => Results.Ok(new { status = "ignored", message = result.Message }),
            BillingWebhookOutcome.InvalidSignature => Results.Json(
                new { error = result.Message },
                statusCode: StatusCodes.Status401Unauthorized),
            BillingWebhookOutcome.BadRequest => Results.BadRequest(new { error = result.Message }),
            BillingWebhookOutcome.Disabled or
            BillingWebhookOutcome.Misconfigured or
            BillingWebhookOutcome.PersistenceUnavailable => Results.Json(
                new { error = result.Message },
                statusCode: StatusCodes.Status503ServiceUnavailable),
            BillingWebhookOutcome.TransientFailure => Results.Json(
                new { error = result.Message },
                statusCode: StatusCodes.Status500InternalServerError),
            _ => Results.StatusCode(StatusCodes.Status500InternalServerError)
        };
    }

    private static async Task<string?> ReadBoundedBodyAsync(
        Stream bodyStream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int totalRead = 0;

        while (true)
        {
            var read = await bodyStream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string? ReadJsonScalar(JsonElement obj, string propertyName)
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

    private static string? GetQueryValue(HttpRequest request, string key)
        => request.Query.TryGetValue(key, out var val) ? val.FirstOrDefault() : null;
}
