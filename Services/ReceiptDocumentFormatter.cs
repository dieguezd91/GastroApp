using System.Globalization;
using System.Net;
using System.Text;
using GastroApp.Models;
using GastroApp.Shared.Pos;

namespace GastroApp.Services;

/// <summary>
/// Formats plain-text tickets, printable HTML (58mm/80mm thermal and A4), and WhatsApp share URLs
/// for completed sales, cancellations, and refunds (P8/M12/M13).
/// </summary>
public static class ReceiptDocumentFormatter
{
    public static string FormatSaleTicketText(
        Sale sale,
        BusinessOperationalSettings? opSettings,
        FiscalDocument? fiscalDoc,
        bool isCopy,
        int printNumber,
        int? orderNumber = null)
    {
        ArgumentNullException.ThrowIfNull(sale);
        var op = opSettings ?? new BusinessOperationalSettings();
        var sb = new StringBuilder();

        AppendHeader(sb, op, $"COMPROBANTE DE VENTA #{sale.Id}", isCopy, printNumber);
        if (orderNumber != null)
            sb.AppendLine($"*** PEDIDO N.º {orderNumber} ***");
        sb.AppendLine($"Fecha: {PosFormat.DateTimeText(sale.Date)}");
        sb.AppendLine($"Operador: {(string.IsNullOrWhiteSpace(sale.CreatedByUsername) ? "Sin registro" : sale.CreatedByUsername)}");
        if (sale.Status == SaleStatus.Cancelled)
        {
            sb.AppendLine("*** VENTA ANULADA ***");
        }

        sb.AppendLine(new string('-', 36));
        foreach (var item in sale.Items ?? [])
        {
            sb.AppendLine($"{item.Quantity} x {item.ProductName} @ {PosFormat.Money(item.Price)} = {PosFormat.Money(item.Subtotal)}");
            if (!string.IsNullOrWhiteSpace(item.SelectedOptionsSummary))
                sb.AppendLine($"   [{item.SelectedOptionsSummary}]");
            if (!string.IsNullOrWhiteSpace(item.Notes))
                sb.AppendLine($"   Obs: {item.Notes}");
            if (item.DiscountAmount > 0m)
                sb.AppendLine($"   Desc. línea: -{PosFormat.Money(item.DiscountAmount)}");
        }
        sb.AppendLine(new string('-', 36));

        if (sale.DiscountAmount > 0m)
        {
            sb.AppendLine($"Subtotal: {PosFormat.Money(sale.Subtotal)}");
            sb.AppendLine($"Descuento: -{PosFormat.Money(sale.DiscountAmount)}");
        }
        sb.AppendLine($"TOTAL: {PosFormat.Money(sale.Total)}");

        if (!string.IsNullOrWhiteSpace(sale.DiscountAuthorizedByUsername))
            sb.AppendLine($"Desc. autorizado por: {sale.DiscountAuthorizedByUsername}");

        if (sale.Payments is { Count: > 0 })
        {
            sb.AppendLine("Pagos:");
            foreach (var p in sale.Payments)
            {
                var line = $" - {PosFormat.PaymentLabel(p.PaymentMethod)}: {PosFormat.Money(p.Amount)}";
                if (p.PaymentMethod == PaymentMethod.Cash && p.ReceivedAmount.HasValue)
                    line += $" (Recibido: {PosFormat.Money(p.ReceivedAmount.Value)}, Vuelto: {PosFormat.Money(p.Change)})";
                sb.AppendLine(line);
            }
        }
        if (sale.Payments?.Sum(p => p.TipAmount) is > 0m and var tip)
            sb.AppendLine($"Propina (aparte de la venta): {PosFormat.Money(tip)}");

        AppendFiscalSection(sb, fiscalDoc, fiscalDoc == null ? null : ArcaProtocol.BreakdownForSale(sale, fiscalDoc.VoucherType));
        AppendFooter(sb, op, fiscalDoc);
        return sb.ToString().TrimEnd();
    }

    /// <summary>What an account owes, for the people to check it before paying.</summary>
    public static string FormatPreBillHtml(AccountView view, Sale pending, BusinessOperationalSettings settings)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(settings.CommercialName)) sb.AppendLine(settings.CommercialName.Trim());
        var account = view.Account;
        sb.AppendLine(account.IsTakeaway ? $"Pedido {view.Main?.Number}: {account.Name}" : $"Mesa: {account.Name}")
            .AppendLine($"Fecha: {PosFormat.DateTimeText(BusinessClock.Now)}")
            .AppendLine($"{(account.IsTakeaway ? "Tomó" : "Mozo")}: {account.WaiterUsername}");
        void Optional(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) sb.AppendLine($"{label}: {value}");
        }
        Optional("Dirección", account.Address);
        Optional("Referencias", account.AddressNotes);
        Optional("Teléfono", account.Phone);
        if (view.PromisedText is { } promised) sb.AppendLine(promised);
        foreach (var notes in view.Orders.Select(o => o.Notes)) Optional("Aclaraciones", account.IsTakeaway ? notes : null);
        sb.AppendLine(new string('-', 36));
        // The rounds are joined: people only care about what they had.
        foreach (var item in pending.Items.GroupBy(i => (i.ProductName, i.Price, i.SelectedOptionsSummary)))
        {
            var units = item.Sum(i => i.Quantity);
            sb.AppendLine($"{units} x {item.Key.ProductName} @ {PosFormat.Money(item.Key.Price)} = {PosFormat.Money(units * item.Key.Price)}");
            if (!string.IsNullOrWhiteSpace(item.Key.SelectedOptionsSummary)) sb.AppendLine($"   [{item.Key.SelectedOptionsSummary}]");
        }
        sb.AppendLine(new string('-', 36));
        if (pending.DiscountAmount > 0m) sb.AppendLine($"Descuento: -{PosFormat.Money(pending.DiscountAmount)}");
        if (view.PaidOnAccount > 0m) sb.AppendLine($"Pagos parciales: -{PosFormat.Money(view.PaidOnAccount)}");
        sb.AppendLine($"TOTAL A PAGAR: {PosFormat.Money(pending.Total - view.PaidOnAccount)}")
            .Append(ChangeText(account, pending.Total - view.PaidOnAccount))
            .AppendLine("La propina no está incluida.").Append("Documento no válido como factura.");
        return FormatPrintableHtml($"Precuenta {TableAccount.DisplayName(view.Account.Name)}", sb.ToString(), settings.PaperWidth, isCopy: false, printNumber: 1, fiscalDoc: null,
            banner: account.Channel switch { SalesChannel.Delivery => "ENVÍO", SalesChannel.Pickup => "RETIRO", _ => "PRECUENTA" });
    }

    // What the courier has to know before leaving.
    private static string ChangeText(TableAccount account, decimal due) => (due, account) switch
    {
        ( <= 0m, _) or (_, { ExpectedPayment: null }) => string.Empty,
        (_, { ExpectedPayment: PaymentMethod.Cash, PaysWith: { } bill }) when bill > due =>
            $"Paga con {PosFormat.Money(bill)}. Vuelto: {PosFormat.Money(bill - due)}\n",
        (_, { ExpectedPayment: { } method }) => $"Paga con: {PosFormat.PaymentLabel(method)}\n"
    };

    public static string FormatCancellationReceiptText(
        Sale sale,
        BusinessOperationalSettings? opSettings,
        FiscalDocument? creditNote)
    {
        ArgumentNullException.ThrowIfNull(sale);
        var op = opSettings ?? new BusinessOperationalSettings();
        var sb = new StringBuilder();

        AppendHeader(sb, op, $"COMPROBANTE DE ANULACIÓN — VENTA #{sale.Id}", isCopy: false, printNumber: 1);
        sb.AppendLine($"Venta original: #{sale.Id} ({PosFormat.DateTimeText(sale.Date)})");
        if (sale.CancelledAt.HasValue)
            sb.AppendLine($"Anulada el: {PosFormat.DateTimeText(sale.CancelledAt.Value)}");
        if (!string.IsNullOrWhiteSpace(sale.CancelledByUsername))
            sb.AppendLine($"Operador: {sale.CancelledByUsername}");
        if (!string.IsNullOrWhiteSpace(sale.CancellationReason))
            sb.AppendLine($"Motivo: {sale.CancellationReason}");
        sb.AppendLine($"Importe anulado: {PosFormat.Money(sale.Total)}");

        AppendFiscalSection(sb, creditNote, creditNote == null ? null : ArcaProtocol.BreakdownForSale(sale, creditNote.VoucherType));
        AppendFooter(sb, op, creditNote);
        return sb.ToString().TrimEnd();
    }

    public static string FormatRefundReceiptText(
        Sale sale,
        SaleRefund refund,
        BusinessOperationalSettings? opSettings,
        FiscalDocument? creditNote)
    {
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentNullException.ThrowIfNull(refund);
        var op = opSettings ?? new BusinessOperationalSettings();
        var sb = new StringBuilder();

        AppendHeader(sb, op, $"COMPROBANTE DE DEVOLUCIÓN #{refund.Id}", isCopy: false, printNumber: 1);
        sb.AppendLine($"Venta asociada: #{sale.Id}");
        sb.AppendLine($"Fecha: {PosFormat.DateTimeText(refund.Date)}");
        sb.AppendLine($"Operador: {(string.IsNullOrWhiteSpace(refund.Username) ? "Sin registro" : refund.Username)}");
        if (!string.IsNullOrWhiteSpace(refund.Reason))
            sb.AppendLine($"Motivo: {refund.Reason}");

        sb.AppendLine(new string('-', 36));
        foreach (var line in refund.Lines ?? [])
        {
            var prodName = (line.SaleItemIndex >= 0 && line.SaleItemIndex < sale.Items.Count)
                ? sale.Items[line.SaleItemIndex].ProductName
                : $"Ítem #{line.SaleItemIndex + 1}";
            var disp = line.Disposition == RefundDisposition.Restock ? "Vuelve a stock" : "Merma";
            sb.AppendLine($"{line.Quantity} x {prodName} ({disp}) = {PosFormat.Money(line.Amount)}");
        }
        sb.AppendLine(new string('-', 36));
        sb.AppendLine($"TOTAL DEVUELTO: {PosFormat.Money(refund.Total)}");

        foreach (var p in refund.Payments ?? [])
        {
            sb.AppendLine($"Reintegro {PosFormat.PaymentLabel(p.PaymentMethod)}: {PosFormat.Money(p.Amount)}");
        }

        AppendFiscalSection(sb, creditNote, creditNote == null ? null : ArcaProtocol.BreakdownForRefund(sale, refund, creditNote.VoucherType));
        AppendFooter(sb, op, creditNote);
        return sb.ToString().TrimEnd();
    }

    public static string BuildWhatsAppShareUrl(string plainText)
        => $"https://wa.me/?text={Uri.EscapeDataString(plainText ?? string.Empty)}";

    public static string FormatPrintableHtml(
        string title,
        string plainText,
        PrinterPaperWidth paperWidth,
        bool isCopy,
        int printNumber,
        FiscalDocument? fiscalDoc,
        string? banner = null)
    {
        var widthCss = paperWidth switch
        {
            PrinterPaperWidth.Thermal58mm => "58mm",
            PrinterPaperWidth.A4 => "210mm",
            _ => "80mm"
        };
        var bodyPadding = paperWidth == PrinterPaperWidth.A4 ? "16mm" : "4mm";
        var fontSize = paperWidth == PrinterPaperWidth.Thermal58mm ? "11px"
            : paperWidth == PrinterPaperWidth.A4 ? "13px"
            : "12px";

        var encodedTitle = WebUtility.HtmlEncode(title ?? "Comprobante");
        var encodedText = WebUtility.HtmlEncode(plainText ?? string.Empty);
        var copyLabel = banner ?? (isCopy ? $"COPIA · REIMPRESIÓN #{Math.Max(2, printNumber)}" : "ORIGINAL");
        var copyBannerStyle = isCopy
            ? "border: 2px solid #111; padding: 4px 6px; font-weight: 800; text-align: center; margin-bottom: 8px; letter-spacing: 0.08em;"
            : "border: 1px dashed #666; padding: 3px 6px; font-weight: 700; text-align: center; margin-bottom: 8px; letter-spacing: 0.06em;";

        var fiscalBlock = string.Empty;
        if (fiscalDoc?.Status == FiscalDocumentStatus.Authorized && !string.IsNullOrWhiteSpace(fiscalDoc.Cae))
        {
            var voucherLabel = WebUtility.HtmlEncode(ArcaProtocol.VoucherLabel(fiscalDoc.VoucherType));
            var numberFormatted = $"{fiscalDoc.PointOfSale:D5}-{(fiscalDoc.VoucherNumber ?? 0):D8}";
            var caeEncoded = WebUtility.HtmlEncode(fiscalDoc.Cae);
            var expEncoded = fiscalDoc.CaeExpiresAt.HasValue
                ? WebUtility.HtmlEncode(fiscalDoc.CaeExpiresAt.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture))
                : "—";
            var qrSection = !string.IsNullOrWhiteSpace(fiscalDoc.ArcaQrUrl)
                ? $"<img class=\"fiscal-qr\" src=\"{QrImage.DataUri(fiscalDoc.ArcaQrUrl, 6)}\" alt=\"QR de ARCA\" />"
                : string.Empty;

            fiscalBlock = $"""
                <div class="fiscal-box">
                    <div><strong>{voucherLabel} N.º {numberFormatted}</strong></div>
                    <div><strong>CAE:</strong> {caeEncoded} · <strong>Vto.:</strong> {expEncoded}</div>
                    {qrSection}
                </div>
                """;
        }

        return $$"""
            <!DOCTYPE html>
            <html lang="es-AR">
            <head>
                <meta charset="utf-8" />
                <title>{{encodedTitle}}</title>
                <style>
                    @page { size: {{widthCss}} auto; margin: 0; }
                    * { box-sizing: border-box; }
                    body {
                        font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
                        width: {{widthCss}};
                        max-width: 100%;
                        margin: 0 auto;
                        padding: {{bodyPadding}};
                        color: #111;
                        background: #fff;
                        font-size: {{fontSize}};
                        line-height: 1.38;
                    }
                    pre {
                        margin: 0;
                        white-space: pre-wrap;
                        word-break: break-word;
                        font-family: inherit;
                    }
                    .copy-banner { {{copyBannerStyle}} }
                    .fiscal-box {
                        margin-top: 10px;
                        border-top: 1px dashed #333;
                        padding-top: 8px;
                        font-size: 0.92em;
                    }
                    .fiscal-qr {
                        display: block;
                        width: 40mm;
                        height: 40mm;
                        margin: 6px auto 0;
                    }
                </style>
            </head>
            <body>
                <div class="copy-banner">{{copyLabel}}</div>
                <pre>{{encodedText}}</pre>
                {{fiscalBlock}}
            </body>
            </html>
            """;
    }

    private static void AppendHeader(StringBuilder sb, BusinessOperationalSettings op, string heading, bool isCopy, int printNumber)
    {
        if (!string.IsNullOrWhiteSpace(op.CommercialName))
            sb.AppendLine(op.CommercialName.Trim());
        if (!string.IsNullOrWhiteSpace(op.Address))
            sb.AppendLine(op.Address.Trim());
        if (!string.IsNullOrWhiteSpace(op.Phone))
            sb.AppendLine($"Tel.: {op.Phone.Trim()}");
        if (!string.IsNullOrWhiteSpace(op.ArcaEmitterCuit))
            sb.AppendLine($"CUIT: {op.ArcaEmitterCuit}");

        sb.AppendLine(new string('=', 36));
        sb.AppendLine(heading);
        sb.AppendLine(isCopy ? $"COPIA (Reimpresión #{Math.Max(2, printNumber)})" : "ORIGINAL");
        sb.AppendLine(new string('=', 36));
    }

    // Ley 27.743 / RG 5614/2024: B vouchers to final consumers show the IVA they contain under this title.
    public const string TransparencyLegendTitle = "Régimen de Transparencia Fiscal al Consumidor (Ley 27.743)";

    private static readonly CultureInfo ArgentineCulture = CultureInfo.GetCultureInfo("es-AR");

    private static void AppendFiscalSection(StringBuilder sb, FiscalDocument? fiscalDoc, IReadOnlyList<FiscalVatLine>? vatLines)
    {
        if (fiscalDoc == null) return;

        sb.AppendLine(new string('-', 36));
        if (fiscalDoc.Status == FiscalDocumentStatus.Authorized)
        {
            sb.AppendLine($"{ArcaProtocol.VoucherLabel(fiscalDoc.VoucherType)} {fiscalDoc.PointOfSale:D5}-{(fiscalDoc.VoucherNumber ?? 0):D8}");
            sb.AppendLine($"CAE: {fiscalDoc.Cae}");
            if (fiscalDoc.CaeExpiresAt.HasValue)
                sb.AppendLine($"Vto. CAE: {fiscalDoc.CaeExpiresAt.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}");
            sb.AppendLine($"Emitido: {(fiscalDoc.IssuedOn ?? DateOnly.FromDateTime(BusinessClock.FromUtc(fiscalDoc.CreatedAtUtc))).ToString("dd'/'MM'/'yyyy", CultureInfo.InvariantCulture)}");
            sb.AppendLine($"Cliente: {fiscalDoc.CustomerName} ({fiscalDoc.CustomerDocNumber})");
            if (fiscalDoc.CustomerDocType == 80) sb.AppendLine($"IVA: {ArcaProtocol.VatConditionLabel(fiscalDoc.CustomerVatCondition)}");
            // RG 5003/2021.
            if (fiscalDoc is { VoucherType: FiscalVoucherType.FacturaA or FiscalVoucherType.NotaCreditoA, CustomerVatCondition: CustomerVatCondition.Monotributo })
                sb.AppendLine("El crédito fiscal discriminado en el presente comprobante, sólo podrá ser computado a efectos del Régimen de Sostenimiento e Inclusión Fiscal para Pequeños Contribuyentes de la Ley Nº 27.618.");
            AppendVatDetail(sb, fiscalDoc, vatLines);
        }
        else if (fiscalDoc.Status is FiscalDocumentStatus.Pending or FiscalDocumentStatus.Contingency)
        {
            sb.AppendLine($"{ArcaProtocol.VoucherLabel(fiscalDoc.VoucherType)} — PENDIENTE DE EMISIÓN ARCA");
        }
        else
        {
            sb.AppendLine($"{ArcaProtocol.VoucherLabel(fiscalDoc.VoucherType)} — RECHAZADA ARCA");
        }
    }

    private static void AppendVatDetail(StringBuilder sb, FiscalDocument fiscalDoc, IReadOnlyList<FiscalVatLine>? vatLines)
    {
        if (ArcaProtocol.IsTypeC(fiscalDoc.VoucherType)) return;

        if (ArcaProtocol.IsTypeB(fiscalDoc.VoucherType))
        {
            sb.AppendLine(TransparencyLegendTitle);
            sb.AppendLine($"IVA Contenido: {PosFormat.Money(fiscalDoc.VatAmount)}");
            return;
        }

        // A vouchers discriminate IVA: taxable net and the tax of each alícuota.
        sb.AppendLine($"Neto gravado: {PosFormat.Money(fiscalDoc.NetAmount)}");
        var lines = vatLines is { Count: > 0 }
            ? vatLines
            : [new FiscalVatLine(FiscalRules.DefaultSalesVatRate, fiscalDoc.NetAmount, fiscalDoc.VatAmount)];
        foreach (var line in lines)
            sb.AppendLine($"IVA {line.Rate.ToString("0.##", ArgentineCulture)} %: {PosFormat.Money(line.Vat)}");
    }

    private static void AppendFooter(StringBuilder sb, BusinessOperationalSettings op, FiscalDocument? fiscalDoc)
    {
        if (!string.IsNullOrWhiteSpace(op.ReceiptFooterNote))
        {
            sb.AppendLine(new string('-', 36));
            sb.AppendLine(op.ReceiptFooterNote.Trim());
        }
        if (fiscalDoc?.Status != FiscalDocumentStatus.Authorized)
        {
            sb.AppendLine("Documento no válido como factura.");
        }
    }
}
