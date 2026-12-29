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
    string? ErrorMessage,
    // ARCA did not evaluate the voucher (session, outage) or its number was taken: it can be sent again.
    bool CanRetry = false);

/// <summary>A voucher ARCA already has.</summary>
public sealed record ArcaStoredVoucher(string Cae, DateTime? CaeExpiresAt, DateOnly? IssuedOn, int DocType, string DocNumber, decimal Total);

/// <summary>ARCA answered that it could not process the call; the voucher was not evaluated.</summary>
public sealed class ArcaServiceException(string message, bool isOutage = false, Exception? innerException = null) : Exception(message, innerException)
{
    /// <summary>A failure of the service itself: the same request can work in a while.</summary>
    public bool IsOutage => isOutage;
}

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
            var receivesA = customer is { DocType: 80 } && !string.IsNullOrWhiteSpace(customer.DocNumber)
                && VatConditionOf(customer) is CustomerVatCondition.ResponsableInscripto or CustomerVatCondition.Monotributo;
            if (kind == FiscalDocumentKind.CreditNote)
                return receivesA ? FiscalVoucherType.NotaCreditoA : FiscalVoucherType.NotaCreditoB;
            return receivesA ? FiscalVoucherType.FacturaA : FiscalVoucherType.FacturaB;
        }

        return kind == FiscalDocumentKind.CreditNote
            ? FiscalVoucherType.NotaCreditoC
            : FiscalVoucherType.FacturaC;
    }

    public static CustomerVatCondition VatConditionOf(CustomerFiscalInfo? customer) =>
        customer is not { DocType: 80 } ? CustomerVatCondition.ConsumidorFinal
        : customer.VatCondition ?? CustomerVatCondition.ResponsableInscripto;

    public static string VatConditionLabel(CustomerVatCondition condition) => condition switch
    {
        CustomerVatCondition.ResponsableInscripto => "Responsable Inscripto",
        CustomerVatCondition.Monotributo => "Monotributista",
        CustomerVatCondition.Exento => "Exento",
        _ => "Consumidor Final"
    };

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

    /// <summary>
    /// Splits a voucher total into net and IVA per alícuota. Parts are (rate, gross amount) pairs whose
    /// gross already includes IVA; their sum is scaled to <paramref name="totalAmount"/> so a sale-level
    /// discount is prorated across rates. The largest rate absorbs the rounding so the lines add up to the total.
    /// C vouchers carry no IVA and return no lines.
    /// </summary>
    public static IReadOnlyList<FiscalVatLine> ComputeVatBreakdown(
        IEnumerable<(decimal Rate, decimal Gross)> parts,
        decimal totalAmount,
        FiscalVoucherType voucherType)
    {
        if (IsTypeC(voucherType))
            return Array.Empty<FiscalVatLine>();

        var total = Math.Round(Math.Max(0m, totalAmount), 2, MidpointRounding.AwayFromZero);
        var groups = parts
            .Where(p => p.Gross > 0m)
            .GroupBy(p => p.Rate)
            .OrderBy(g => g.Key)
            .Select(g => (Rate: g.Key, Gross: g.Sum(p => p.Gross)))
            .ToList();
        var grossSum = groups.Sum(g => g.Gross);
        if (total == 0m)
            return Array.Empty<FiscalVatLine>();
        if (grossSum == 0m)
            groups = [(FiscalRules.DefaultSalesVatRate, total)];

        // Round every share to cents, then give the rounding remainder to the largest rate so it can absorb it.
        var shares = groups
            .Select(g => Math.Round(g.Gross * total / grossSum, 2, MidpointRounding.AwayFromZero))
            .ToArray();
        var largest = groups.IndexOf(groups.MaxBy(g => g.Gross));
        shares[largest] += total - shares.Sum();
        if (shares[largest] < 0m)
        {
            // Only reachable for totals of a few cents spread over many rates: bill it all at the largest rate.
            Array.Clear(shares);
            shares[largest] = total;
        }

        var lines = new List<FiscalVatLine>(groups.Count);
        for (var i = 0; i < groups.Count; i++)
        {
            if (shares[i] <= 0m) continue;
            var net = Math.Round(shares[i] / (1m + groups[i].Rate / 100m), 2, MidpointRounding.AwayFromZero);
            lines.Add(new FiscalVatLine(groups[i].Rate, net, shares[i] - net));
        }
        return lines;
    }

    /// <summary>Per-rate IVA of a whole sale (invoice or cancellation credit note), from its immutable lines.</summary>
    public static IReadOnlyList<FiscalVatLine> BreakdownForSale(Sale sale, FiscalVoucherType voucherType)
    {
        ArgumentNullException.ThrowIfNull(sale);
        return ComputeVatBreakdown(
            (sale.Items ?? []).Where(i => i != null).Select(i => (i.EffectiveVatRate, i.Subtotal)),
            sale.Total,
            voucherType);
    }

    /// <summary>Per-rate IVA of a partial refund: each refunded line keeps the rate it was sold with.</summary>
    public static IReadOnlyList<FiscalVatLine> BreakdownForRefund(Sale sale, SaleRefund refund, FiscalVoucherType voucherType)
    {
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentNullException.ThrowIfNull(refund);
        var items = sale.Items ?? [];
        return ComputeVatBreakdown(
            (refund.Lines ?? []).Select(l => (
                l.SaleItemIndex >= 0 && l.SaleItemIndex < items.Count && items[l.SaleItemIndex] != null
                    ? items[l.SaleItemIndex].EffectiveVatRate
                    : FiscalRules.DefaultSalesVatRate,
                l.Amount)),
            refund.Total,
            voucherType);
    }

    public static bool IsTypeC(FiscalVoucherType voucherType)
        => voucherType is FiscalVoucherType.FacturaC or FiscalVoucherType.NotaCreditoC;

    public static bool IsTypeB(FiscalVoucherType voucherType)
        => voucherType is FiscalVoucherType.FacturaB or FiscalVoucherType.NotaCreditoB;

    // WSFEv1 AlicIva Id per rate (FEParamGetTiposIva).
    private static int AlicIvaId(decimal rate) => rate switch
    {
        0m => 3,
        2.5m => 9,
        5m => 8,
        10.5m => 4,
        21m => 5,
        27m => 6,
        _ => throw new InvalidOperationException($"La alícuota de IVA {rate.ToString(CultureInfo.InvariantCulture)} % no está habilitada en ARCA.")
    };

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
        var gen = utcNow.AddMinutes(-10).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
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

    public static string BuildLoginCmsEnvelope(string signedRequest) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/" xmlns:wsaa="http://wsaa.view.sua.dvadac.desein.afip.gov">
          <soapenv:Header/>
          <soapenv:Body>
            <wsaa:loginCms>
              <wsaa:in0>{signedRequest}</wsaa:in0>
            </wsaa:loginCms>
          </soapenv:Body>
        </soapenv:Envelope>
        """;

    public static ArcaTicket ParseLoginCmsResponse(string soapXml)
    {
        var doc = XDocument.Parse(soapXml);
        static string? Value(XContainer container, string name) => container.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
        if (Value(doc, "loginCmsReturn") is { Length: > 0 } answer)
        {
            var ticket = XDocument.Parse(answer);
            if (Value(ticket, "token") is { Length: > 0 } token && Value(ticket, "sign") is { Length: > 0 } sign && Value(ticket, "expirationTime") is { } expires)
                return new ArcaTicket(token, sign, DateTimeOffset.Parse(expires, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime);
        }

        var code = Value(doc, "faultcode") ?? string.Empty;
        if (code.EndsWith("coe.alreadyAuthenticated", StringComparison.Ordinal))
            throw new ArcaServiceException("ARCA ya entregó un acceso que sigue vigente y este sistema no lo tiene. Se renueva solo cuando ese acceso venza, en 12 horas como máximo.");
        throw new ArcaServiceException($"ARCA no aceptó el ingreso de este sistema: {Value(doc, "faultstring") ?? "no dio un motivo"}.",
            isOutage: code.Length == 0 || code.Contains("wsaa.", StringComparison.Ordinal) || code.EndsWith("wsn.unavailable", StringComparison.Ordinal));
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

    public static string BuildFeCompConsultarEnvelope(string token, string sign, string cuit, int pointOfSale, int cbteTipo, long number)
    {
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <soap:Envelope xmlns:soap="{SoapNs.NamespaceName}" xmlns:fe="{FeNs.NamespaceName}">
              <soap:Body>
                <fe:FECompConsultar>
                  <fe:Auth>
                    <fe:Token>{WebUtility.HtmlEncode(token)}</fe:Token>
                    <fe:Sign>{WebUtility.HtmlEncode(sign)}</fe:Sign>
                    <fe:Cuit>{WebUtility.HtmlEncode(cuit)}</fe:Cuit>
                  </fe:Auth>
                  <fe:FeCompConsReq>
                    <fe:CbteTipo>{cbteTipo}</fe:CbteTipo>
                    <fe:CbteNro>{number}</fe:CbteNro>
                    <fe:PtoVta>{pointOfSale}</fe:PtoVta>
                  </fe:FeCompConsReq>
                </fe:FECompConsultar>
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
        var cbteFch = request.IssueDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var totalStr = request.TotalAmount.ToString("0.00", CultureInfo.InvariantCulture);
        var netStr = request.NetAmount.ToString("0.00", CultureInfo.InvariantCulture);
        var vatStr = request.VatAmount.ToString("0.00", CultureInfo.InvariantCulture);

        // A/B vouchers report every alícuota; legacy requests without lines keep the single 21 % entry.
        var vatLines = IsTypeC(request.VoucherType)
            ? Array.Empty<FiscalVatLine>()
            : request.VatLines is { Count: > 0 }
                ? request.VatLines
                : request.VatAmount > 0m
                    ? [new FiscalVatLine(FiscalRules.DefaultSalesVatRate, request.NetAmount, request.VatAmount)]
                    : Array.Empty<FiscalVatLine>();
        var ivaXml = vatLines.Count > 0
            ? $"""
                <fe:Iva>
                {string.Concat(vatLines.Select(l => $"""
                  <fe:AlicIva>
                    <fe:Id>{AlicIvaId(l.Rate)}</fe:Id>
                    <fe:BaseImp>{l.Net.ToString("0.00", CultureInfo.InvariantCulture)}</fe:BaseImp>
                    <fe:Importe>{l.Vat.ToString("0.00", CultureInfo.InvariantCulture)}</fe:Importe>
                  </fe:AlicIva>
                """))}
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
                        <fe:CondicionIVAReceptorId>{(int)request.CustomerVatCondition}</fe:CondicionIVAReceptorId>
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
        ThrowIfNotProcessed(doc);
        // An error comes with number 0, which must not be read as "no vouchers yet".
        if (Errors(doc).FirstOrDefault() is { Message: not null } error) throw new ArcaServiceException(error.Message);
        var cbteNro = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "CbteNro")?.Value;
        return long.TryParse(cbteNro, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new ArcaServiceException("ARCA no informó el último comprobante autorizado.");
    }

    /// <summary>Null when ARCA has no voucher with that number.</summary>
    public static ArcaStoredVoucher? ParseFeCompConsultarResponse(string soapXml)
    {
        var doc = XDocument.Parse(soapXml);
        ThrowIfNotProcessed(doc);
        var found = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "ResultGet");
        string? Value(string name) => found?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
        if (found == null)
            return Errors(doc).FirstOrDefault(e => e.Code != NotFoundCode) is { Message: not null } error ? throw new ArcaServiceException(error.Message) : null;
        if (!string.Equals(Value("Resultado"), "A", StringComparison.OrdinalIgnoreCase) || Value("CodAutorizacion") is not { Length: > 0 } cae) return null;
        return new ArcaStoredVoucher(cae, ParseDate(Value("FchVto")), ParseDate(Value("CbteFch")) is { } day ? DateOnly.FromDateTime(day) : null,
            int.TryParse(Value("DocTipo"), NumberStyles.None, CultureInfo.InvariantCulture, out var docType) ? docType : 0,
            Value("DocNro") ?? string.Empty,
            decimal.TryParse(Value("ImpTotal"), NumberStyles.Number, CultureInfo.InvariantCulture, out var total) ? total : 0m);
    }

    private const int NotFoundCode = 602;
    private const int NumberOrDateTakenCode = 10016;

    // Internal errors of the service, a session that expired, or an emitter that did not authorize this application.
    private static bool IsServiceError(int code) => code is >= 500 and <= 601;

    private static IEnumerable<(int Code, string? Message)> Errors(XDocument doc) =>
        doc.Descendants().Where(e => e.Name.LocalName == "Err").Select(e => (
            int.TryParse(e.Elements().FirstOrDefault(x => x.Name.LocalName == "Code")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? code : 0,
            e.Elements().FirstOrDefault(x => x.Name.LocalName == "Msg")?.Value.Trim()));

    private static void ThrowIfNotProcessed(XDocument doc)
    {
        if (Errors(doc).FirstOrDefault(e => IsServiceError(e.Code)) is { Message: not null } error) throw new ArcaServiceException(error.Message);
        if (doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Fault") is { } fault)
            throw new ArcaServiceException(fault.Elements().FirstOrDefault(e => e.Name.LocalName == "faultstring")?.Value ?? "ARCA no pudo procesar el pedido.");
    }

    private static DateTime? ParseDate(string? text) =>
        DateTime.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day) ? day : null;

    public static ArcaCaeParseResult ParseFeCaeSolicitarResponse(string soapXml)
    {
        var doc = XDocument.Parse(soapXml);
        ThrowIfNotProcessed(doc);
        var det = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "FECAEDetResponse");
        var resultado = det?.Elements().FirstOrDefault(e => e.Name.LocalName == "Resultado")?.Value
            ?? doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Resultado")?.Value;

        if (string.Equals(resultado, "A", StringComparison.OrdinalIgnoreCase))
        {
            var cae = det?.Elements().FirstOrDefault(e => e.Name.LocalName == "CAE")?.Value;
            var expRaw = det?.Elements().FirstOrDefault(e => e.Name.LocalName == "CAEFchVto")?.Value;
            var nroRaw = det?.Elements().FirstOrDefault(e => e.Name.LocalName == "CbteDesde")?.Value;

            var expDate = ParseDate(expRaw);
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
        var numberTaken = doc.Descendants().Any(e => e.Name.LocalName == "Code" && e.Value.Trim() == NumberOrDateTakenCode.ToString(CultureInfo.InvariantCulture));
        return new ArcaCaeParseResult(false, null, null, null, errText, numberTaken);
    }
}
