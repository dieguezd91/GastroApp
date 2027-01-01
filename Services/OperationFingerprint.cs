using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Computes deterministic SHA-256 fingerprints for client-idempotent operations.</summary>
public static class OperationFingerprint
{
    public static string ForSaleCheckout(Sale sale)
    {
        ArgumentNullException.ThrowIfNull(sale);
        var sb = new StringBuilder();
        sb.Append("sale|")
            .Append((int)sale.DiscountType).Append('|')
            .Append(Norm(sale.DiscountValue)).Append('|')
            .Append(sale.RecordedOffline ? '1' : '0').Append('|')
            .Append(sale.ClientRecordedAt is { } recordedAt ? BusinessClock.ToUtc(recordedAt).ToString("O", CultureInfo.InvariantCulture) : string.Empty)
            .Append("|items:");

        foreach (var item in sale.Items ?? [])
        {
            var notes = string.IsNullOrWhiteSpace(item.Notes) ? string.Empty : item.Notes.Trim();
            var options = string.IsNullOrWhiteSpace(item.SelectedOptionsSummary) ? string.Empty : item.SelectedOptionsSummary.Trim();
            sb.Append(item.ProductId).Append(':')
                .Append(item.ProductName ?? string.Empty).Append(':')
                .Append(Norm(item.Price)).Append(':')
                .Append(item.Quantity).Append(':')
                .Append(notes).Append(':');
            if (!string.IsNullOrEmpty(options))
            {
                sb.Append(options).Append(':');
            }
            sb.Append((int)item.DiscountType).Append(':')
                .Append(Norm(item.DiscountValue)).Append(';');
        }

        sb.Append("|payments:");
        foreach (var payment in (sale.Payments ?? []).OrderBy(p => (int)p.PaymentMethod))
        {
            sb.Append((int)payment.PaymentMethod).Append(':')
                .Append(Norm(payment.Amount)).Append(':')
                .Append(payment.ReceivedAmount.HasValue ? Norm(payment.ReceivedAmount.Value) : string.Empty);
            // Only when there is one: the operations stored before tips existed keep their fingerprint.
            if (payment.TipAmount != 0m) sb.Append(":tip:").Append(Norm(payment.TipAmount));
            sb.Append(';');
        }

        return Hash(sb.ToString());
    }

    public static string ForSaleRefund(
        int saleId,
        string? reason,
        IEnumerable<SaleRefundLine>? lines,
        IEnumerable<SaleRefundPayment>? payments)
    {
        var sb = new StringBuilder();
        sb.Append("refund|")
            .Append(saleId).Append('|')
            .Append((reason ?? string.Empty).Trim())
            .Append("|lines:");

        foreach (var line in (lines ?? []).OrderBy(l => l.SaleItemIndex))
        {
            sb.Append(line.SaleItemIndex).Append(':')
                .Append(line.Quantity).Append(':')
                .Append((int)line.Disposition).Append(';');
        }

        sb.Append("|payments:");
        foreach (var payment in (payments ?? []).OrderBy(p => (int)p.PaymentMethod))
        {
            sb.Append((int)payment.PaymentMethod).Append(':')
                .Append(Norm(payment.Amount)).Append(';');
        }

        return Hash(sb.ToString());
    }

    // Only what the waiter wrote: a retry may change its age or whether the kitchen was told.
    public static string ForOrder(OrderRequest order) => Hash("order|" + System.Text.Json.JsonSerializer.Serialize(new
    {
        Reference = order.Reference?.Trim(),
        Notes = order.Notes?.Trim(),
        order.TakenByUserId,
        order.Lines
    }));

    public static string ForDelivery(OrderRequest order, DeliveryDetails details) =>
        Hash($"delivery|{ForOrder(order)}|{System.Text.Json.JsonSerializer.Serialize(details)}");

    public static string ForAddition(OrderRequest order, int accountId, decimal? paysWith) =>
        Hash($"addition|{ForOrder(order)}|{accountId}|{(paysWith is { } bill ? Norm(bill) : string.Empty)}");

    public static string ForCashMovement(CashMovementType type, decimal amount, string? reason)
    {
        var raw = $"cash_move|{(int)type}|{Norm(amount)}|{(reason ?? string.Empty).Trim()}";
        return Hash(raw);
    }

    public static string ForCashClose(
        int registerId,
        IEnumerable<(decimal Denomination, int Quantity)> lines,
        string? reason)
    {
        var sb = new StringBuilder();
        sb.Append("cash_close|")
            .Append(registerId).Append('|')
            .Append((reason ?? string.Empty).Trim())
            .Append("|lines:");

        foreach (var line in (lines ?? []).OrderBy(l => l.Denomination))
        {
            sb.Append(Norm(line.Denomination)).Append(':')
                .Append(line.Quantity).Append(';');
        }

        return Hash(sb.ToString());
    }

    private static string Norm(decimal value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (text.Contains('.'))
        {
            text = text.TrimEnd('0').TrimEnd('.');
        }

        return text;
    }

    private static string Hash(string payload)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes);
    }
}
