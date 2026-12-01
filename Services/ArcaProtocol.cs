using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using GastroApp.Models;

namespace GastroApp.Services;

public sealed record ArcaCaeParseResult(
    bool IsAuthorized,
    long? VoucherNumber,
    string? Cae,
    DateTime? CaeExpiresAt,
    string? ErrorMessage);

/// <summary>Pure AFIP/ARCA WSAA &amp; WSFEv1 protocol rules, amount calculations, QR builder, and SOAP XML helpers.</summary>
public static class ArcaProtocol
{
    private static readonly XNamespace SoapNs = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace FeNs = "http://ar.gov.afip.dif.FEV1/";

    public static FiscalVoucherType ResolveVoucherType(
        TaxCondition businessCondition,
        FiscalDocumentKind kind,
        CustomerFiscalInfo? customer)
    {
        if (businessCondition == TaxCondition.ResponsableInscripto)
        {
            var isCuitReceiver = customer is { DocType: 80 } && !string.IsNullOrWhiteSpace(customer.DocNumber);
            if (kind == FiscalDocumentKind.CreditNote)
                return isCuitReceiver ? FiscalVoucherType.NotaCreditoA : FiscalVoucherType.NotaCreditoB;
            return isCuitReceiver ? FiscalVoucherType.FacturaA : FiscalVoucherType.FacturaB;
        }

        return kind == FiscalDocumentKind.CreditNote
            ? FiscalVoucherType.NotaCreditoC
            : FiscalVoucherType.FacturaC;
    }

    public static string VoucherLabel(FiscalVoucherType voucherType) => voucherType switch
    {
        FiscalVoucherType.FacturaA => "Factura A",
        FiscalVoucherType.FacturaB => "Factura B",
        FiscalVoucherType.FacturaC => "Factura C",
        FiscalVoucherType.NotaCreditoA => "Nota de Crédito A",
        FiscalVoucherType.NotaCreditoB => "Nota de Crédito B",
        FiscalVoucherType.NotaCreditoC => "Nota de Crédito C",
        _ => voucherType.ToString()
    };

    public static (decimal NetAmount, decimal VatAmount) ComputeAmounts(decimal totalAmount, FiscalVoucherType voucherType)
    {
        var total = Math.Round(Math.Max(0m, totalAmount), 2, MidpointRounding.AwayFromZero);
        if (voucherType is FiscalVoucherType.FacturaC or FiscalVoucherType.NotaCreditoC)
        {
            return (total, 0m);
        }

        var net = Math.Round(total / 1.21m, 2, MidpointRounding.AwayFromZero);
        var vat = Math.Round(total - net, 2, MidpointRounding.AwayFromZero);
        return (net, vat);
    }

    public static string BuildArcaQrUrl(
        string emitterCuit,
        int pointOfSale,
        FiscalVoucherType voucherType,
        long voucherNumber,
        DateTime issueDate,
        decimal totalAmount,
        int customerDocType,
        string? customerDocNumber,
        string cae)
    {
        var cuitNum = long.TryParse(emitterCuit, NumberStyles.None, CultureInfo.InvariantCulture, out var c) ? c : 0L;
        var docRec = long.TryParse(customerDocNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var d) ? d : 0L;
        var caeNum = long.TryParse(cae, NumberStyles.None, CultureInfo.InvariantCulture, out var a) ? a : 0L;

        var payload = new
        {
            ver = 1,
            fecha = issueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            cuit = cuitNum,
            ptoVta = pointOfSale,
            tipoCmp = (int)voucherType,
            nroCmp = voucherNumber,
            importe = Math.Round(totalAmount, 2, MidpointRounding.AwayFromZero),
            moneda = "PES",
            ctz = 1,
            tipoDocRec = customerDocType,
            nroDocRec = docRec,
            tipoCodAut = "E",
            codAut = caeNum
        };

        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        var encoded = Convert.ToBase64String(jsonBytes);
        return $"https://www.arca.gob.ar/fe/qr/?p={Uri.EscapeDataString(encoded)}";
    }

    public static string BuildWsaaLoginTicketRequestXml(DateTime utcNow, string service = "wsfe")
    {
        var uniqueId = new DateTimeOffset(utcNow).ToUnixTimeSeconds();
        var gen = utcNow.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var exp = utcNow.AddMinutes(10).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var encodedService = WebUtility.HtmlEncode(service);

        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <loginTicketRequest version="1.0">
              <header>
                <uniqueId>{uniqueId}</uniqueId>
                <generationTime>{gen}</generationTime>
                <expirationTime>{exp}</expirationTime>
              </header>
              <service>{encodedService}</service>
            </loginTicketRequest>
            """;
    }

    public static string BuildFeCompUltimoAutorizadoEnvelope(
        string token,
        string sign,
        string cuit,
        int pointOfSale,
        int cbteTipo)
    {
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <soap:Envelope xmlns:soap="{SoapNs.NamespaceName}" xmlns:fe="{FeNs.NamespaceName}">
              <soap:Body>
                <fe:FECompUltimoAutorizado>
                  <fe:Auth>
                    <fe:Token>{WebUtility.HtmlEncode(token)}</fe:Token>
                    <fe:Sign>{WebUtility.HtmlEncode(sign)}</fe:Sign>
                    <fe:Cuit>{WebUtility.HtmlEncode(cuit)}</fe:Cuit>
                  </fe:Auth>
                  <fe:PtoVta>{pointOfSale}</fe:PtoVta>
                  <fe:CbteTipo>{cbteTipo}</fe:CbteTipo>
                </fe:FECompUltimoAutorizado>
              </soap:Body>
            </soap:Envelope>
            """;
    }

    public static string BuildFeCaeSolicitarEnvelope(
        ArcaAuthorizationRequest request,
        string token,
        string sign,
        long nextVoucherNumber)
    {
        var cbteFch = request.IssueDateUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var totalStr = request.TotalAmount.ToString("0.00", CultureInfo.InvariantCulture);
        var netStr = request.NetAmount.ToString("0.00", CultureInfo.InvariantCulture);
        var vatStr = request.VatAmount.ToString("0.00", CultureInfo.InvariantCulture);

        var ivaXml = request.VatAmount > 0m
            ? $"""
                <fe:Iva>
                  <fe:AlicIva>
                    <fe:Id>5</fe:Id>
                    <fe:BaseImp>{netStr}</fe:BaseImp>
                    <fe:Importe>{vatStr}</fe:Importe>
                  </fe:AlicIva>
                </fe:Iva>
                """
            : string.Empty;

        var assocXml = request.AssociatedVoucherType.HasValue && request.AssociatedPointOfSale.HasValue && request.AssociatedVoucherNumber.HasValue
            ? $"""
                <fe:CbtesAsoc>
                  <fe:CbteAsoc>
                    <fe:Tipo>{(int)request.AssociatedVoucherType.Value}</fe:Tipo>
                    <fe:PtoVta>{request.AssociatedPointOfSale.Value}</fe:PtoVta>
                    <fe:Nro>{request.AssociatedVoucherNumber.Value}</fe:Nro>
                  </fe:CbteAsoc>
                </fe:CbtesAsoc>
                """
            : string.Empty;

        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <soap:Envelope xmlns:soap="{SoapNs.NamespaceName}" xmlns:fe="{FeNs.NamespaceName}">
              <soap:Body>
                <fe:FECAESolicitar>
                  <fe:Auth>
                    <fe:Token>{WebUtility.HtmlEncode(token)}</fe:Token>
                    <fe:Sign>{WebUtility.HtmlEncode(sign)}</fe:Sign>
                    <fe:Cuit>{WebUtility.HtmlEncode(request.EmitterCuit)}</fe:Cuit>
                  </fe:Auth>
                  <fe:FeCAEReq>
                    <fe:FeCabReq>
                      <fe:CantReg>1</fe:CantReg>
                      <fe:PtoVta>{request.PointOfSale}</fe:PtoVta>
                      <fe:CbteTipo>{(int)request.VoucherType}</fe:CbteTipo>
                    </fe:FeCabReq>
                    <fe:FeDetReq>
                      <fe:FECAEDetRequest>
                        <fe:Concepto>1</fe:Concepto>
                        <fe:DocTipo>{request.CustomerDocType}</fe:DocTipo>
                        <fe:DocNro>{WebUtility.HtmlEncode(request.CustomerDocNumber)}</fe:DocNro>
                        <fe:CbteDesde>{nextVoucherNumber}</fe:CbteDesde>
                        <fe:CbteHasta>{nextVoucherNumber}</fe:CbteHasta>
                        <fe:CbteFch>{cbteFch}</fe:CbteFch>
                        <fe:ImpTotal>{totalStr}</fe:ImpTotal>
                        <fe:ImpTotConc>0.00</fe:ImpTotConc>
                        <fe:ImpNeto>{netStr}</fe:ImpNeto>
                        <fe:ImpOpEx>0.00</fe:ImpOpEx>
                        <fe:ImpTrib>0.00</fe:ImpTrib>
                        <fe:ImpIVA>{vatStr}</fe:ImpIVA>
                        <fe:MonId>PES</fe:MonId>
                        <fe:MonCotiz>1</fe:MonCotiz>
                        {assocXml}
                        {ivaXml}
                      </fe:FECAEDetRequest>
                    </fe:FeDetReq>
                  </fe:FeCAEReq>
                </fe:FECAESolicitar>
              </soap:Body>
            </soap:Envelope>
            """;
    }

    public static long ParseFeCompUltimoAutorizadoResponse(string soapXml)
    {
        var doc = XDocument.Parse(soapXml);
        var cbteNro = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "CbteNro")?.Value;
        return long.TryParse(cbteNro, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0L;
    }

    public static ArcaCaeParseResult ParseFeCaeSolicitarResponse(string soapXml)
    {
        var doc = XDocument.Parse(soapXml);
        var det = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "FECAEDetResponse");
        var resultado = det?.Elements().FirstOrDefault(e => e.Name.LocalName == "Resultado")?.Value
            ?? doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Resultado")?.Value;

        if (string.Equals(resultado, "A", StringComparison.OrdinalIgnoreCase))
        {
            var cae = det?.Elements().FirstOrDefault(e => e.Name.LocalName == "CAE")?.Value;
            var expRaw = det?.Elements().FirstOrDefault(e => e.Name.LocalName == "CAEFchVto")?.Value;
            var nroRaw = det?.Elements().FirstOrDefault(e => e.Name.LocalName == "CbteDesde")?.Value;

            DateTime? expDate = DateTime.TryParseExact(expRaw, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDate)
                ? parsedDate
                : null;
            long? voucherNro = long.TryParse(nroRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedNro)
                ? parsedNro
                : null;

            return new ArcaCaeParseResult(true, voucherNro, cae, expDate, null);
        }

        var messages = doc.Descendants()
            .Where(e => e.Name.LocalName == "Msg")
            .Select(e => e.Value?.Trim())
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct()
            .ToList();

        var errText = messages.Count > 0
            ? string.Join(" | ", messages)
            : "ARCA rechazó el comprobante sin detalle adicional.";
        return new ArcaCaeParseResult(false, null, null, null, errText);
    }
}
