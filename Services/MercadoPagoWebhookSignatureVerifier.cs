using System.Security.Cryptography;
using System.Text;

namespace GastroApp.Services;

/// <summary>Validates Mercado Pago webhook x-signature HMAC-SHA256 headers and replay windows.</summary>
public static class MercadoPagoWebhookSignatureVerifier
{
    // 1e11 seconds is past the year 5000, so any value from here up is a millisecond timestamp.
    private const long MillisecondTimestampThreshold = 100_000_000_000;

    public static bool Verify(
        string webhookSecret,
        string? xSignatureHeader,
        string? xRequestId,
        string? dataId,
        int toleranceSeconds = 300,
        DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(webhookSecret) ||
            string.IsNullOrWhiteSpace(xSignatureHeader) ||
            string.IsNullOrWhiteSpace(xRequestId) ||
            string.IsNullOrWhiteSpace(dataId))
        {
            return false;
        }

        string? tsRaw = null;
        string? v1Raw = null;

        var segments = xSignatureHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var segment in segments)
        {
            var separatorIndex = segment.IndexOf('=');
            if (separatorIndex <= 0 || separatorIndex == segment.Length - 1)
            {
                continue;
            }

            var key = segment[..separatorIndex].Trim();
            var value = segment[(separatorIndex + 1)..].Trim();

            if (key.Equals("ts", StringComparison.OrdinalIgnoreCase))
            {
                tsRaw = value;
            }
            else if (key.Equals("v1", StringComparison.OrdinalIgnoreCase))
            {
                v1Raw = value;
            }
        }

        if (string.IsNullOrWhiteSpace(tsRaw) || string.IsNullOrWhiteSpace(v1Raw))
        {
            return false;
        }

        if (!long.TryParse(tsRaw, out var timestampRaw) || timestampRaw <= 0)
        {
            return false;
        }

        // Mercado Pago documents ts in milliseconds; accept seconds too. Only the replay window
        // uses the converted value: the signed manifest below keeps the raw ts.
        var timestampUnixSeconds = timestampRaw >= MillisecondTimestampThreshold
            ? timestampRaw / 1000
            : timestampRaw;

        if (toleranceSeconds > 0)
        {
            var now = utcNow ?? DateTime.UtcNow;
            var nowUnixSeconds = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)).ToUnixTimeSeconds();
            if (Math.Abs(nowUnixSeconds - timestampUnixSeconds) > toleranceSeconds)
            {
                return false;
            }
        }

        var normalizedDataId = dataId.Trim().ToLowerInvariant();
        var manifest = $"id:{normalizedDataId};request-id:{xRequestId.Trim()};ts:{tsRaw};";

        var secretBytes = Encoding.UTF8.GetBytes(webhookSecret);
        var manifestBytes = Encoding.UTF8.GetBytes(manifest);

        byte[] computedHash;
        using (var hmac = new HMACSHA256(secretBytes))
        {
            computedHash = hmac.ComputeHash(manifestBytes);
        }

        var computedHex = Convert.ToHexString(computedHash).ToLowerInvariant();
        var receivedHex = v1Raw.Trim().ToLowerInvariant();

        var computedBytes = Encoding.ASCII.GetBytes(computedHex);
        var receivedBytes = Encoding.ASCII.GetBytes(receivedHex);

        return computedBytes.Length == receivedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(computedBytes, receivedBytes);
    }
}
