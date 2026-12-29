using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GastroApp.Tests;

public class ArcaAccessTests
{
    /// <summary>WSAA: checks the signed request and counts the tickets it gave.</summary>
    private sealed class FakeWsaa : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public TimeSpan Lifetime { get; set; } = TimeSpan.FromHours(12);
        public (string Code, string Text)? Fault { get; set; }
        public Uri? LastUrl { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUrl = request.RequestUri;
            if (Fault is { } fault)
                return Answer(HttpStatusCode.InternalServerError, $"<soapenv:Fault><faultcode xmlns:ns1=\"http://xml.apache.org/axis/\">ns1:{fault.Code}</faultcode><faultstring>{fault.Text}</faultstring></soapenv:Fault>");

            var body = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var cms = new SignedCms();
            cms.Decode(Convert.FromBase64String(body.Descendants(XName.Get("in0", "http://wsaa.view.sua.dvadac.desein.afip.gov")).Single().Value));
            cms.CheckSignature(verifySignatureOnly: true);
            Assert.Single(cms.Certificates);
            Assert.Equal("1.3.14.3.2.26", cms.SignerInfos[0].DigestAlgorithm.Value);
            var asked = XDocument.Parse(Encoding.UTF8.GetString(cms.ContentInfo.Content));
            Assert.Equal("wsfe", asked.Root!.Element("service")!.Value);

            var ticket = $"<?xml version=\"1.0\"?><loginTicketResponse version=\"1.0\"><header><expirationTime>{DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(-3)).Add(Lifetime):yyyy-MM-ddTHH:mm:ss.fffzzz}</expirationTime></header><credentials><token>TOKEN{Calls}</token><sign>SIGN{Calls}</sign></credentials></loginTicketResponse>";
            return Answer(HttpStatusCode.OK, $"<loginCmsResponse xmlns=\"http://wsaa.view.sua.dvadac.desein.afip.gov\"><loginCmsReturn>{WebUtility.HtmlEncode(ticket)}</loginCmsReturn></loginCmsResponse>");
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string body) => new(status)
        {
            Content = new StringContent($"<soapenv:Envelope xmlns:soapenv=\"http://schemas.xmlsoap.org/soap/envelope/\"><soapenv:Body>{body}</soapenv:Body></soapenv:Envelope>", Encoding.UTF8, "text/xml")
        };
    }

    private static string NewCertificate()
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=mandil, SERIALNUMBER=CUIT 20123456786", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        return Convert.ToBase64String(certificate.Export(X509ContentType.Pkcs12, "clave"));
    }

    private static ArcaAccess Start(FakeWsaa wsaa, string certificate, WorkspaceTestDatabase? database = null, string password = "clave") =>
        new(wsaa, Options.Create(new ArcaOptions
        {
            Enabled = true,
            HomologationCertificate = certificate,
            HomologationCertificatePassword = password
        }), NullLogger<ArcaAccess>.Instance, database);

    [Fact]
    public async Task OneTicket_ServesEverybody_AndSurvivesARestartEncrypted()
    {
        await using var database = await WorkspaceTestDatabase.CreateSqliteAsync();
        var (wsaa, certificate) = (new FakeWsaa(), NewCertificate());
        var access = Start(wsaa, certificate, database);

        var tickets = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => access.GetTicketAsync(ArcaEnvironment.Homologation)));
        Assert.All(tickets, t => Assert.Equal(("TOKEN1", "SIGN1"), (t.Token, t.Sign)));
        Assert.InRange(tickets[0].ExpiresAtUtc, DateTime.UtcNow.AddHours(11.9), DateTime.UtcNow.AddHours(12.1));
        Assert.Equal("https://wsaahomo.afip.gov.ar/ws/services/LoginCms", wsaa.LastUrl!.ToString());

        Assert.Equal("TOKEN1", (await Start(wsaa, certificate, database).GetTicketAsync(ArcaEnvironment.Homologation)).Token);
        Assert.Equal(1, wsaa.Calls);
        await using (var db = database.CreateDbContext())
            Assert.DoesNotContain("TOKEN1", Encoding.UTF8.GetString((await db.ArcaAccessTickets.SingleAsync()).Content));

        // The ticket of another certificate is not readable: a new one replaces it.
        Assert.Equal("TOKEN2", (await Start(wsaa, NewCertificate(), database).GetTicketAsync(ArcaEnvironment.Homologation)).Token);
        await using (var db = database.CreateDbContext())
            Assert.Equal(1, await db.ArcaAccessTickets.CountAsync());
    }

    [Fact]
    public async Task AnExpiredTicket_IsRenewed()
    {
        var wsaa = new FakeWsaa { Lifetime = TimeSpan.FromSeconds(30) };
        var access = Start(wsaa, NewCertificate());
        await access.GetTicketAsync(ArcaEnvironment.Homologation);
        Assert.Equal("TOKEN2", (await access.GetTicketAsync(ArcaEnvironment.Homologation)).Token);
    }

    [Theory]
    [InlineData("coe.alreadyAuthenticated", "El CEE ya posee un TA valido", "Se renueva solo", false)]
    [InlineData("coe.notAuthorized", "Computador no autorizado a acceder al servicio", "Computador no autorizado", false)]
    [InlineData("wsaa.unavailable", "Servicio no disponible", "Servicio no disponible", true)]
    public async Task ARejectedSignIn_SaysWhy_AndIsNotRepeatedForEveryVoucher(string code, string text, string expected, bool isOutage)
    {
        var wsaa = new FakeWsaa { Fault = (code, text) };
        var access = Start(wsaa, NewCertificate());
        var error = await Assert.ThrowsAsync<ArcaServiceException>(() => access.GetTicketAsync(ArcaEnvironment.Homologation));
        Assert.Contains(expected, error.Message);
        Assert.Equal(isOutage, error.IsOutage);
        await Assert.ThrowsAsync<ArcaServiceException>(() => access.GetTicketAsync(ArcaEnvironment.Homologation));
        Assert.Equal(1, wsaa.Calls);
    }

    [Fact]
    public async Task WithoutAUsableCertificate_TheVoucherWaitsWithTheReason()
    {
        var (wsaa, certificate) = (new FakeWsaa(), NewCertificate());
        Assert.Equal("20123456786", Start(wsaa, certificate).ProviderCuit(ArcaEnvironment.Homologation));
        foreach (var (access, reason) in new[]
        {
            (Start(wsaa, ""), "falta configurar el certificado"),
            (Start(wsaa, "no es base64"), "no se puede leer el certificado"),
            (Start(wsaa, certificate, password: "otra"), "no se puede leer el certificado")
        })
        {
            Assert.Null(access.ProviderCuit(ArcaEnvironment.Homologation));
            var client = new ArcaHttpClient(new HttpClient(wsaa), Options.Create(new ArcaOptions { Enabled = true }), NullLogger<ArcaHttpClient>.Instance, access);
            var outcome = await client.AuthorizeAsync(new ArcaAuthorizationRequest("20111111112", 1, FiscalVoucherType.FacturaC,
                ArcaEnvironment.Homologation, DateTime.UtcNow, 99, "0", 1000m, 0m, 1000m));
            Assert.Equal(ArcaAuthorizationResultKind.Deferred, outcome.Kind);
            Assert.Contains(reason, outcome.ErrorMessage);
        }
        Assert.Equal(0, wsaa.Calls);
    }
}
