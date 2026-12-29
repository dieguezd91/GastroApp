using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GastroApp.Services;

/// <summary>What identifies this application in every call to an ARCA service, for about twelve hours.</summary>
public sealed record ArcaTicket(string Token, string Sign, DateTime ExpiresAtUtc);

public interface IArcaAccess
{
    /// <exception cref="ArcaServiceException">There is no ticket; the message is for the operator.</exception>
    Task<ArcaTicket> GetTicketAsync(ArcaEnvironment environment, CancellationToken cancellationToken = default);

    /// <summary>The CUIT each customer authorizes in ARCA: the one of the certificate. Null without a usable certificate.</summary>
    string? ProviderCuit(ArcaEnvironment environment);
}

/// <summary>
/// Signs in to ARCA (WSAA) with the certificate of the provider, which serves every business that authorized it.
/// ARCA refuses another ticket while one is valid, so the ticket is shared by everybody and outlives a restart.
/// </summary>
public sealed partial class ArcaAccess(
    IHttpClientFactory httpClients,
    IOptions<ArcaOptions> options,
    ILogger<ArcaAccess> logger,
    IDbContextFactory<GastroDbContext>? dbFactory = null) : IArcaAccess
{
    // ARCA asks to wait after a failure of its own, and not to insist with a request that it rejected.
    private static readonly TimeSpan RetryAfterOutage = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryAfterRejection = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ExpirationMargin = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CertificateWarning = TimeSpan.FromDays(30);

    private readonly ConcurrentDictionary<ArcaEnvironment, Session> _sessions = new();

    private sealed class Session
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ArcaTicket? Ticket { get; set; }
        public string? Failure { get; set; }
        public DateTime RetryAtUtc { get; set; }
    }

    public async Task<ArcaTicket> GetTicketAsync(ArcaEnvironment environment, CancellationToken cancellationToken = default)
    {
        var session = _sessions.GetOrAdd(environment, _ => new Session());
        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsValid(session.Ticket)) return session.Ticket!;
            if (session.Failure != null && DateTime.UtcNow < session.RetryAtUtc) throw new ArcaServiceException(session.Failure);

            var key = CertificateBytes(environment);
            session.Ticket = await LoadAsync(environment, key).ConfigureAwait(false);
            if (IsValid(session.Ticket)) return session.Ticket!;

            try
            {
                // Not cancelled with the caller: ARCA would keep a valid ticket that nobody received.
                session.Ticket = await SignInAsync(environment, key).ConfigureAwait(false);
                session.Failure = null;
            }
            catch (ArcaServiceException ex)
            {
                session.Failure = ex.Message;
                session.RetryAtUtc = DateTime.UtcNow + (ex.IsOutage ? RetryAfterOutage : RetryAfterRejection);
                logger.LogWarning(ex.InnerException, "ARCA WSAA sign in failed for {Environment}: {Message}", environment, ex.Message);
                throw;
            }

            await StoreAsync(environment, key, session.Ticket).ConfigureAwait(false);
            return session.Ticket;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public string? ProviderCuit(ArcaEnvironment environment)
    {
        try
        {
            using var certificate = OpenCertificate(environment, CertificateBytes(environment));
            return CuitOfSubject().Match(certificate.Subject) is { Success: true } match ? match.Groups[1].Value : null;
        }
        catch (ArcaServiceException)
        {
            return null;
        }
    }

    private static bool IsValid(ArcaTicket? ticket) => ticket != null && ticket.ExpiresAtUtc - ExpirationMargin > DateTime.UtcNow;

    private async Task<ArcaTicket> SignInAsync(ArcaEnvironment environment, byte[] key)
    {
        string signedRequest;
        using (var certificate = OpenCertificate(environment, key))
        {
            if (certificate.NotAfter.ToUniversalTime() - DateTime.UtcNow < CertificateWarning)
                logger.LogWarning("The ARCA certificate for {Environment} expires on {ExpiresAt:yyyy-MM-dd}", environment, certificate.NotAfter);
            signedRequest = Sign(ArcaProtocol.BuildWsaaLoginTicketRequestXml(DateTime.UtcNow), certificate);
        }

        try
        {
            var endpoint = environment == ArcaEnvironment.Production ? options.Value.WsaaProductionUrl : options.Value.WsaaHomologationUrl;
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(ArcaProtocol.BuildLoginCmsEnvelope(signedRequest), Encoding.UTF8, "text/xml")
            };
            message.Headers.Add("SOAPAction", "\"\"");
            using var http = httpClients.CreateClient(nameof(ArcaAccess));
            using var response = await http.SendAsync(message, CancellationToken.None).ConfigureAwait(false);
            // A rejection comes as a SOAP fault with an error status: its body says why.
            return ArcaProtocol.ParseLoginCmsResponse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException or FormatException)
        {
            throw new ArcaServiceException("no se pudo conectar con el ingreso de ARCA.", isOutage: true, ex);
        }
    }

    private static string Sign(string request, X509Certificate2 certificate)
    {
        var cms = new SignedCms(new ContentInfo(Encoding.UTF8.GetBytes(request)));
        // The WSAA specification asks for SHA1+RSA; the default of .NET is SHA-256.
        cms.ComputeSignature(new CmsSigner(certificate) { IncludeOption = X509IncludeOption.EndCertOnly, DigestAlgorithm = new Oid(Sha1) });
        return Convert.ToBase64String(cms.Encode());
    }

    private byte[] CertificateBytes(ArcaEnvironment environment)
    {
        var configured = environment == ArcaEnvironment.Production ? options.Value.ProductionCertificate : options.Value.HomologationCertificate;
        if (string.IsNullOrWhiteSpace(configured)) throw new ArcaServiceException("falta configurar el certificado de ARCA de este sistema.");
        try
        {
            return Convert.FromBase64String(configured);
        }
        catch (FormatException ex)
        {
            throw new ArcaServiceException(UnreadableCertificate, innerException: ex);
        }
    }

    private X509Certificate2 OpenCertificate(ArcaEnvironment environment, byte[] key)
    {
        try
        {
            var certificate = X509CertificateLoader.LoadPkcs12(key,
                environment == ArcaEnvironment.Production ? options.Value.ProductionCertificatePassword : options.Value.HomologationCertificatePassword);
            if (certificate.HasPrivateKey) return certificate;
            certificate.Dispose();
        }
        catch (CryptographicException ex)
        {
            throw new ArcaServiceException(UnreadableCertificate, innerException: ex);
        }

        throw new ArcaServiceException(UnreadableCertificate);
    }

    private const string Sha1 = "1.3.14.3.2.26";
    private const string UnreadableCertificate = "no se puede leer el certificado de ARCA de este sistema.";

    // ---- Stored ticket. Whoever has it can invoice for every customer until it expires, so it is encrypted with the certificate. ----

    private async Task<ArcaTicket?> LoadAsync(ArcaEnvironment environment, byte[] key)
    {
        if (dbFactory == null) return null;
        await using var db = await dbFactory.CreateDbContextAsync().ConfigureAwait(false);
        var stored = await db.ArcaAccessTickets.AsNoTracking().FirstOrDefaultAsync(t => t.Environment == environment).ConfigureAwait(false);
        try
        {
            return stored == null ? null : JsonSerializer.Deserialize<ArcaTicket>(Decrypt(stored.Content, key));
        }
        catch (CryptographicException)
        {
            // It belongs to another certificate.
            return null;
        }
    }

    private async Task StoreAsync(ArcaEnvironment environment, byte[] key, ArcaTicket ticket)
    {
        if (dbFactory == null) return;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync().ConfigureAwait(false);
            var stored = await db.ArcaAccessTickets.FirstOrDefaultAsync(t => t.Environment == environment).ConfigureAwait(false);
            if (stored == null) db.ArcaAccessTickets.Add(stored = new ArcaAccessTicket { Environment = environment });
            stored.Content = Encrypt(JsonSerializer.SerializeToUtf8Bytes(ticket), key);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (DatabaseFailure.IsCauseOf(ex))
        {
            // It still works until the application restarts.
            logger.LogWarning(ex, "The ARCA ticket for {Environment} could not be stored", environment);
        }
    }

    private static byte[] Encrypt(byte[] plain, byte[] key)
    {
        var content = new byte[AesGcm.NonceByteSizes.MaxSize + AesGcm.TagByteSizes.MaxSize + plain.Length];
        var (nonce, tag, cipher) = Parts(content);
        RandomNumberGenerator.Fill(nonce.Span);
        using var aes = CipherFor(key);
        aes.Encrypt(nonce.Span, plain, cipher.Span, tag.Span);
        return content;
    }

    private static byte[] Decrypt(byte[] content, byte[] key)
    {
        if (content.Length < AesGcm.NonceByteSizes.MaxSize + AesGcm.TagByteSizes.MaxSize) throw new CryptographicException("The stored ticket is incomplete.");
        var (nonce, tag, cipher) = Parts(content);
        var plain = new byte[cipher.Length];
        using var aes = CipherFor(key);
        aes.Decrypt(nonce.Span, cipher.Span, tag.Span, plain);
        return plain;
    }

    private static (Memory<byte> Nonce, Memory<byte> Tag, Memory<byte> Cipher) Parts(Memory<byte> content)
    {
        var (nonce, tag) = (AesGcm.NonceByteSizes.MaxSize, AesGcm.TagByteSizes.MaxSize);
        return (content[..nonce], content.Slice(nonce, tag), content[(nonce + tag)..]);
    }

    private static AesGcm CipherFor(byte[] key) =>
        new(HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, info: "arca-access-ticket"u8.ToArray()), AesGcm.TagByteSizes.MaxSize);

    [GeneratedRegex(@"CUIT (\d{11})")]
    private static partial Regex CuitOfSubject();
}
