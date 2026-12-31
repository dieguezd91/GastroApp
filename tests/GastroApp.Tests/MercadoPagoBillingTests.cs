using System.Net;
using System.Security.Cryptography;
using System.Text;
using GastroApp.Data;
using GastroApp.Models;
using GastroApp.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GastroApp.Tests;

public class MercadoPagoBillingTests
{
    private sealed class SqliteDbContextFactory : IDbContextFactory<GastroDbContext>
    {
        private readonly DbContextOptions<GastroDbContext> _options;

        public SqliteDbContextFactory(DbContextOptions<GastroDbContext> options)
        {
            _options = options;
        }

        public GastroDbContext CreateDbContext() => new(_options);
    }

    private sealed class FakeMercadoPagoClient : IMercadoPagoClient
    {
        public Func<DateTime>? UtcNowProvider { get; set; }
        public Func<MercadoPagoCreatePreapprovalRequest, MercadoPagoPreapprovalResult>? OnCreate { get; set; }
        public Dictionary<string, MercadoPagoPreapprovalSnapshot> Preapprovals { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, MercadoPagoAuthorizedPaymentSnapshot> AuthorizedPayments { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ThrowTransientOnPreapprovalIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> RejectCancelIds { get; } = new(StringComparer.Ordinal);
        public List<string> CancelledIds { get; } = new();
        public Action? BeforeCancel { get; set; }
        public int GetPreapprovalCallCount { get; private set; }

        public Task<MercadoPagoPreapprovalResult> CreatePreapprovalAsync(
            MercadoPagoCreatePreapprovalRequest request,
            CancellationToken cancellationToken = default)
        {
            if (OnCreate != null)
            {
                return Task.FromResult(OnCreate(request));
            }

            var id = $"mp-pre-{Guid.NewGuid():N}"[..20];
            return Task.FromResult(new MercadoPagoPreapprovalResult(
                id,
                "pending",
                $"https://www.mercadopago.com.ar/subscriptions/checkout?preapproval_id={id}",
                null,
                UtcNowProvider?.Invoke() ?? DateTime.UtcNow));
        }

        public Task<MercadoPagoPreapprovalSnapshot?> GetPreapprovalAsync(
            string preapprovalId,
            CancellationToken cancellationToken = default)
        {
            GetPreapprovalCallCount++;
            if (ThrowTransientOnPreapprovalIds.Contains(preapprovalId))
            {
                throw new HttpRequestException("Simulated transient MP outage", null, HttpStatusCode.BadGateway);
            }

            return Task.FromResult(Preapprovals.TryGetValue(preapprovalId, out var snap) ? snap : null);
        }

        public Task<MercadoPagoAuthorizedPaymentSnapshot?> GetAuthorizedPaymentAsync(
            string authorizedPaymentId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(AuthorizedPayments.TryGetValue(authorizedPaymentId, out var snap) ? snap : null);

        public Task CancelPreapprovalAsync(
            string preapprovalId,
            CancellationToken cancellationToken = default)
        {
            BeforeCancel?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (RejectCancelIds.Contains(preapprovalId))
            {
                throw new InvalidOperationException("MP rejected the cancellation");
            }

            CancelledIds.Add(preapprovalId);
            return Task.CompletedTask;
        }
    }

    private static async Task<(SqliteConnection Connection, IDbContextFactory<GastroDbContext> Factory)> CreateMigratedFactoryAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<GastroDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        IDbContextFactory<GastroDbContext> factory = new SqliteDbContextFactory(options);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        return (connection, factory);
    }

    private static string SignWebhook(string secret, string dataId, string requestId, long timestamp)
    {
        var manifest = $"id:{dataId.Trim().ToLowerInvariant()};request-id:{requestId.Trim()};ts:{timestamp};";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(manifest))).ToLowerInvariant();
        return $"ts={timestamp},v1={hash}";
    }

    private static MercadoPagoBillingOptions EnabledOptions(string secret = "whsec_test_12345") => new()
    {
        Enabled = true,
        AccessToken = "APP_USR-test-token",
        WebhookSecret = secret,
        AppBaseUrl = "https://app.mandil.test",
        WebhookTimestampToleranceSeconds = 300,
        SupportContactUrl = "https://mandilapp.com/#planes"
    };

    [Fact]
    public void SignatureVerifier_ValidatesHmac_NormalizesDataId_AndEnforcesReplayWindow()
    {
        const string secret = "super-secret-key";
        var now = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        var ts = new DateTimeOffset(now).ToUnixTimeSeconds();
        const string reqId = "req-abc-123";
        const string dataIdUpper = "2C938084726FCA4801727500000000AB";

        var header = SignWebhook(secret, dataIdUpper, reqId, ts);

        Assert.True(MercadoPagoWebhookSignatureVerifier.Verify(secret, header, reqId, dataIdUpper, 300, now));
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify("wrong-secret", header, reqId, dataIdUpper, 300, now));
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify(secret, header, "other-req", dataIdUpper, 300, now));
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify(secret, header, reqId, "other-id", 300, now));
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify(secret, header, reqId, dataIdUpper, 300, now.AddSeconds(301)));
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify(secret, null, reqId, dataIdUpper, 300, now));
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify(secret, header, null, dataIdUpper, 300, now));
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify(secret, header, reqId, null, 300, now));
    }

    [Fact]
    public async Task FeatureFlagDisabled_AndJsonMode_FailClosedGracefully()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var fakeClient = new FakeMercadoPagoClient();
        var disabledOpts = Options.Create(new MercadoPagoBillingOptions { Enabled = false });

        var disabledService = new BillingSubscriptionService(
            factory,
            disabledOpts,
            fakeClient,
            NullLogger<BillingSubscriptionService>.Instance,
            isPostgresConfigured: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            disabledService.StartCheckoutAsync(1, 1, PlanTier.Local, BillingCycle.Monthly, "owner@cafe.com"));

        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"id":"evt-1","type":"subscription_preapproval","data":{"id":"pre-1"}}"""));
        var webhookResult = await BillingEndpoints.HandleMercadoPagoWebhookAsync(context, disabledService, CancellationToken.None);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ((IStatusCodeHttpResult)webhookResult).StatusCode);

        // JSON fallback mode returns safe empty overview without touching EF Core.
        var jsonModeService = new BillingSubscriptionService(
            factory,
            Options.Create(EnabledOptions()),
            fakeClient,
            NullLogger<BillingSubscriptionService>.Instance,
            isPostgresConfigured: false);

        var overview = await jsonModeService.GetOverviewAsync(1);
        Assert.False(overview.IsPersistenceAvailable);
        Assert.Empty(overview.RecentSubscriptions);

        var jsonContext = new DefaultHttpContext();
        jsonContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"id":"evt-1","type":"subscription_preapproval","data":{"id":"pre-1"}}"""));
        var jsonWebhookResult = await BillingEndpoints.HandleMercadoPagoWebhookAsync(jsonContext, jsonModeService, CancellationToken.None);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ((IStatusCodeHttpResult)jsonWebhookResult).StatusCode);
    }

    [Fact]
    public async Task CheckoutFlow_CreatesPending_BlocksUndefinedPlansAndBadEmails_AndCleansUpOnMpFailure()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var registration = new TenantRegistrationService(factory);
        var reg = await registration.RegisterBusinessAsync("Panadería Alba", "panaderia-alba", "dueno", "Secreta123", "Alba", TaxCondition.Monotributista);

        var now = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        var fakeClient = new FakeMercadoPagoClient();
        var service = new BillingSubscriptionService(
            factory,
            Options.Create(EnabledOptions()),
            fakeClient,
            NullLogger<BillingSubscriptionService>.Instance,
            isPostgresConfigured: true,
            utcNowProvider: () => now);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, (PlanTier)99, BillingCycle.Monthly, "alba@panaderia.com"));

        // Invalid email rejected before creating any subscription row.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, PlanTier.Local, BillingCycle.Monthly, "not-an-email"));

        // Valid checkout creates Pending subscription with init_point.
        var checkout = await service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, PlanTier.Local, BillingCycle.Annual, "alba@panaderia.com");
        Assert.StartsWith($"mandil-biz-{reg.Business.Id}-", checkout.ExternalReference);
        Assert.Contains("mercadopago.com", checkout.CheckoutUrl);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var saved = await db.BusinessSubscriptions.SingleAsync(s => s.Id == checkout.SubscriptionId);
            Assert.Equal(BillingSubscriptionState.Pending, saved.State);
            Assert.Equal(PlanTier.Local, saved.PlanTier);
            Assert.Equal(BillingCycle.Annual, saved.BillingCycle);
            Assert.Equal(190800m, saved.AmountArs);
        }

        // MP HTTP failure marks the created pending record Cancelled (checkout_error).
        fakeClient.OnCreate = _ => throw new InvalidOperationException("MP error");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, PlanTier.Recetas, BillingCycle.Monthly, "alba@panaderia.com"));

        await using (var db = await factory.CreateDbContextAsync())
        {
            var errored = await db.BusinessSubscriptions
                .OrderByDescending(s => s.Id)
                .FirstAsync(s => s.BusinessId == reg.Business.Id);
            Assert.Equal(BillingSubscriptionState.Cancelled, errored.State);
            Assert.Equal("checkout_error", errored.ProviderRawStatus);
        }
    }

    [Fact]
    public void SignatureVerifier_AcceptsMillisecondTimestamps_AndEnforcesReplayWindowOnThem()
    {
        // Mercado Pago documents ts in milliseconds (e.g. ts=1742505638683); the HMAC uses the raw value.
        const string secret = "super-secret-key";
        var now = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        var tsMillis = new DateTimeOffset(now).ToUnixTimeMilliseconds();
        const string reqId = "req-ms-1";
        const string dataId = "2c938084726fca4801727500000000ab";

        var header = SignWebhook(secret, dataId, reqId, tsMillis);

        Assert.True(MercadoPagoWebhookSignatureVerifier.Verify(secret, header, reqId, dataId, 300, now));
        Assert.True(MercadoPagoWebhookSignatureVerifier.Verify(secret, header, reqId, dataId, 300, now.AddSeconds(299)));
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify(secret, header, reqId, dataId, 300, now.AddSeconds(301)));
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify(secret, header, reqId, dataId, 300, now.AddSeconds(-301)));
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify("wrong-secret", header, reqId, dataId, 300, now));

        // Non-positive timestamps are rejected even with a valid HMAC.
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify(secret, SignWebhook(secret, dataId, reqId, 0), reqId, dataId, 0, now));
        Assert.False(MercadoPagoWebhookSignatureVerifier.Verify(secret, SignWebhook(secret, dataId, reqId, -5), reqId, dataId, 0, now));
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("{\"id\":\"pre-1\",\"status\":\"pending\",\"init_point\":\"https://www.mercadopago.com.ar/checkout\"}", Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public async Task HttpClient_SendsStartDateOnlyWhenProvided_AsUtcIsoWithMilliseconds()
    {
        var handler = new CapturingHandler();
        var client = new MercadoPagoHttpClient(
            new HttpClient(handler),
            Options.Create(EnabledOptions()),
            NullLogger<MercadoPagoHttpClient>.Instance);

        MercadoPagoCreatePreapprovalRequest Request(DateTime? startDateUtc) => new(
            "Mandil - Local", "ref-1", "a@b.com", 19900m, "ARS", 1, "months", "https://app.mandil.test/settings/billing", "ref-1", startDateUtc);

        await client.CreatePreapprovalAsync(Request(null));
        await client.CreatePreapprovalAsync(Request(new DateTime(2026, 12, 31, 15, 4, 5, 120, DateTimeKind.Utc)));

        using (var withoutStart = System.Text.Json.JsonDocument.Parse(handler.Bodies[0]))
        {
            Assert.False(withoutStart.RootElement.GetProperty("auto_recurring").TryGetProperty("start_date", out var _));
        }

        using var withStart = System.Text.Json.JsonDocument.Parse(handler.Bodies[1]);
        var autoRecurring = withStart.RootElement.GetProperty("auto_recurring");
        Assert.Equal("2026-12-31T15:04:05.120Z", autoRecurring.GetProperty("start_date").GetString());
        Assert.Equal(19900m, autoRecurring.GetProperty("transaction_amount").GetDecimal());
    }

    [Fact]
    public async Task Checkout_DuringTrial_DefersFirstDebitToTrialEnd_OtherwiseChargesImmediately()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var registration = new TenantRegistrationService(factory);
        var trialReg = await registration.RegisterBusinessAsync("Trial Uno", "trial-uno", "dueno", "Secreta123", planTier: PlanTier.Local);
        var expiredReg = await registration.RegisterBusinessAsync("Vencido Dos", "vencido-dos", "dueno", "Secreta123");
        var activeReg = await registration.RegisterBusinessAsync("Activo Tres", "activo-tres", "dueno", "Secreta123");

        var now = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        var trialEnd = now.AddDays(20);
        await using (var db = await factory.CreateDbContextAsync())
        {
            var trial = await db.Businesses.SingleAsync(b => b.Id == trialReg.Business.Id);
            trial.TrialEndsAtUtc = trialEnd;

            var expired = await db.Businesses.SingleAsync(b => b.Id == expiredReg.Business.Id);
            expired.TrialEndsAtUtc = now.AddDays(-1);

            var active = await db.Businesses.SingleAsync(b => b.Id == activeReg.Business.Id);
            active.SubscriptionStatus = SubscriptionStatus.Active;
            active.TrialEndsAtUtc = null;
            active.CurrentPeriodEndsAtUtc = now.AddDays(10);
            await db.SaveChangesAsync();
        }

        var requests = new List<MercadoPagoCreatePreapprovalRequest>();
        var fakeClient = new FakeMercadoPagoClient();
        fakeClient.OnCreate = request =>
        {
            requests.Add(request);
            return new MercadoPagoPreapprovalResult($"mp-pre-{requests.Count}", "pending", "https://www.mercadopago.com.ar/checkout", null, now);
        };
        var service = new BillingSubscriptionService(
            factory,
            Options.Create(EnabledOptions()),
            fakeClient,
            NullLogger<BillingSubscriptionService>.Instance,
            isPostgresConfigured: true,
            utcNowProvider: () => now);

        await service.StartCheckoutAsync(trialReg.Business.Id, trialReg.Owner.Id, PlanTier.Local, BillingCycle.Monthly, "trial@uno.com");
        await service.StartCheckoutAsync(expiredReg.Business.Id, expiredReg.Owner.Id, PlanTier.Recetas, BillingCycle.Monthly, "vencido@dos.com");
        await service.StartCheckoutAsync(activeReg.Business.Id, activeReg.Owner.Id, PlanTier.Local, BillingCycle.Annual, "activo@tres.com");

        Assert.Equal(3, requests.Count);
        Assert.Equal(trialEnd, requests[0].StartDateUtc);
        Assert.Null(requests[1].StartDateUtc);
        Assert.Null(requests[2].StartDateUtc);
    }

    [Fact]
    public async Task WebhookLifecycle_ReconcilesAuthorized_Deduplicates_RetriesFailed_GuardsOrderAndAmount_AndHandlesCancellation()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var now = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        var ts = new DateTimeOffset(now).ToUnixTimeSeconds();
        const string secret = "whsec_test_12345";

        var registration = new TenantRegistrationService(factory);
        var reg = await registration.RegisterBusinessAsync("Café Bruma", "cafe-bruma", "dueno", "Secreta123", "Bruma", TaxCondition.Monotributista);

        var fakeClient = new FakeMercadoPagoClient { UtcNowProvider = () => now };
        var service = new BillingSubscriptionService(
            factory,
            Options.Create(EnabledOptions(secret)),
            fakeClient,
            NullLogger<BillingSubscriptionService>.Instance,
            isPostgresConfigured: true,
            utcNowProvider: () => now);

        // 1. Start Recetas Monthly checkout, simulate transient MP error on first webhook, then retry same notification ID -> activates.
        var recetasCheckout = await service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, PlanTier.Recetas, BillingCycle.Monthly, "bruma@cafe.com");
        fakeClient.ThrowTransientOnPreapprovalIds.Add(recetasCheckout.ProviderPreapprovalId);

        var sig1 = SignWebhook(secret, recetasCheckout.ProviderPreapprovalId, "req-1", ts);
        var transientResult = await service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
            "evt-recetas-auth",
            "subscription_preapproval",
            "updated",
            recetasCheckout.ProviderPreapprovalId,
            sig1,
            "req-1"));
        Assert.Equal(BillingWebhookOutcome.TransientFailure, transientResult.Outcome);

        fakeClient.ThrowTransientOnPreapprovalIds.Remove(recetasCheckout.ProviderPreapprovalId);
        fakeClient.Preapprovals[recetasCheckout.ProviderPreapprovalId] = new MercadoPagoPreapprovalSnapshot(
            recetasCheckout.ProviderPreapprovalId,
            "authorized",
            recetasCheckout.ExternalReference,
            "bruma@cafe.com",
            6900m,
            "ARS",
            now.AddMonths(1),
            now);

        var retryResult = await service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
            "evt-recetas-auth",
            "subscription_preapproval",
            "updated",
            recetasCheckout.ProviderPreapprovalId,
            sig1,
            "req-1"));
        Assert.Equal(BillingWebhookOutcome.Processed, retryResult.Outcome);

        // Duplicate notification ID returns Duplicate without calling MP again.
        var callsBeforeDup = fakeClient.GetPreapprovalCallCount;
        var dupResult = await service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
            "evt-recetas-auth",
            "subscription_preapproval",
            "updated",
            recetasCheckout.ProviderPreapprovalId,
            sig1,
            "req-1"));
        Assert.Equal(BillingWebhookOutcome.Duplicate, dupResult.Outcome);
        Assert.Equal(callsBeforeDup, fakeClient.GetPreapprovalCallCount);

        // 2. Out-of-order older LastModifiedUtc is ignored.
        fakeClient.Preapprovals[recetasCheckout.ProviderPreapprovalId] = new MercadoPagoPreapprovalSnapshot(
            recetasCheckout.ProviderPreapprovalId,
            "paused",
            recetasCheckout.ExternalReference,
            "bruma@cafe.com",
            6900m,
            "ARS",
            now.AddMonths(1),
            now.AddMinutes(-10));
        var staleResult = await service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
            "evt-recetas-stale",
            "subscription_preapproval",
            "updated",
            recetasCheckout.ProviderPreapprovalId,
            SignWebhook(secret, recetasCheckout.ProviderPreapprovalId, "req-2", ts),
            "req-2"));
        Assert.Equal(BillingWebhookOutcome.Ignored, staleResult.Outcome);

        // 3. Upgrade to Local Monthly -> amount tampering is ignored; valid amount supersedes Recetas and activates Local.
        var localCheckout = await service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, PlanTier.Local, BillingCycle.Monthly, "bruma@cafe.com");
        fakeClient.Preapprovals[localCheckout.ProviderPreapprovalId] = new MercadoPagoPreapprovalSnapshot(
            localCheckout.ProviderPreapprovalId,
            "authorized",
            localCheckout.ExternalReference,
            "bruma@cafe.com",
            100m, // Tampered amount!
            "ARS",
            now.AddMonths(1),
            now.AddMinutes(1));
        var tamperedResult = await service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
            "evt-local-tampered",
            "subscription_preapproval",
            "updated",
            localCheckout.ProviderPreapprovalId,
            SignWebhook(secret, localCheckout.ProviderPreapprovalId, "req-3", ts),
            "req-3"));
        Assert.Equal(BillingWebhookOutcome.Ignored, tamperedResult.Outcome);

        // Valid Local authorization.
        fakeClient.Preapprovals[localCheckout.ProviderPreapprovalId] = new MercadoPagoPreapprovalSnapshot(
            localCheckout.ProviderPreapprovalId,
            "authorized",
            localCheckout.ExternalReference,
            "bruma@cafe.com",
            19900m,
            "ARS",
            now.AddMonths(1),
            now.AddMinutes(2));
        var localAuthResult = await service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
            "evt-local-auth",
            "subscription_preapproval",
            "updated",
            localCheckout.ProviderPreapprovalId,
            SignWebhook(secret, localCheckout.ProviderPreapprovalId, "req-4", ts),
            "req-4"));
        Assert.Equal(BillingWebhookOutcome.Processed, localAuthResult.Outcome);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var biz = await db.Businesses.SingleAsync(b => b.Id == reg.Business.Id);
            Assert.Equal(PlanTier.Local, biz.PlanTier);
            Assert.Equal(SubscriptionStatus.Active, biz.SubscriptionStatus);
            Assert.Null(biz.TrialEndsAtUtc);
            Assert.Equal(now.AddMonths(1), biz.CurrentPeriodEndsAtUtc);

            var oldRecetas = await db.BusinessSubscriptions.SingleAsync(s => s.Id == recetasCheckout.SubscriptionId);
            Assert.Equal(BillingSubscriptionState.Superseded, oldRecetas.State);

            var activeLocal = await db.BusinessSubscriptions.SingleAsync(s => s.Id == localCheckout.SubscriptionId);
            Assert.Equal(BillingSubscriptionState.Authorized, activeLocal.State);
        }

        // Duplicate active same-plan & same-cycle checkout is blocked.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, PlanTier.Local, BillingCycle.Monthly, "bruma@cafe.com"));

        // 4. Rejected authorized_payment transitions business to PastDue.
        fakeClient.AuthorizedPayments["pay-rejected-1"] = new MercadoPagoAuthorizedPaymentSnapshot(
            "pay-rejected-1",
            localCheckout.ProviderPreapprovalId,
            "processed",
            "rejected",
            19900m,
            now.AddMinutes(5));
        fakeClient.Preapprovals[localCheckout.ProviderPreapprovalId] = fakeClient.Preapprovals[localCheckout.ProviderPreapprovalId] with
        {
            LastModifiedUtc = now.AddMinutes(5)
        };
        var rejectedPayResult = await service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
            "evt-pay-rejected",
            "subscription_authorized_payment",
            "payment.updated",
            "pay-rejected-1",
            SignWebhook(secret, "pay-rejected-1", "req-5", ts),
            "req-5"));
        Assert.Equal(BillingWebhookOutcome.Processed, rejectedPayResult.Outcome);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var biz = await db.Businesses.SingleAsync(b => b.Id == reg.Business.Id);
            Assert.Equal(SubscriptionStatus.PastDue, biz.SubscriptionStatus);
        }

        // 5. Re-authorize then cancel while period is still in the future -> remains Active until period ends; once past, Suspended.
        fakeClient.Preapprovals[localCheckout.ProviderPreapprovalId] = fakeClient.Preapprovals[localCheckout.ProviderPreapprovalId] with
        {
            Status = "authorized",
            LastModifiedUtc = now.AddMinutes(6)
        };
        await service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
            "evt-reauth",
            "subscription_preapproval",
            "updated",
            localCheckout.ProviderPreapprovalId,
            SignWebhook(secret, localCheckout.ProviderPreapprovalId, "req-6", ts),
            "req-6"));

        await service.CancelSubscriptionAsync(reg.Business.Id, reg.Owner.Id, localCheckout.SubscriptionId);
        Assert.Contains(localCheckout.ProviderPreapprovalId, fakeClient.CancelledIds);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var biz = await db.Businesses.SingleAsync(b => b.Id == reg.Business.Id);
            Assert.Equal(SubscriptionStatus.Active, biz.SubscriptionStatus);
        }

        // 6. Paused status on a new active subscription -> PastDue; cancelled when period expired -> Suspended.
        var secondCheckout = await service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, PlanTier.Recetas, BillingCycle.Annual, "bruma@cafe.com");
        fakeClient.Preapprovals[secondCheckout.ProviderPreapprovalId] = new MercadoPagoPreapprovalSnapshot(
            secondCheckout.ProviderPreapprovalId,
            "authorized",
            secondCheckout.ExternalReference,
            "bruma@cafe.com",
            66000m,
            "ARS",
            now.AddMinutes(-1),
            now.AddMinutes(7));
        await service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
            "evt-second-auth",
            "subscription_preapproval",
            "updated",
            secondCheckout.ProviderPreapprovalId,
            SignWebhook(secret, secondCheckout.ProviderPreapprovalId, "req-7", ts),
            "req-7"));

        // Pause -> PastDue
        fakeClient.Preapprovals[secondCheckout.ProviderPreapprovalId] = fakeClient.Preapprovals[secondCheckout.ProviderPreapprovalId] with
        {
            Status = "paused",
            LastModifiedUtc = now.AddMinutes(8)
        };
        await service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
            "evt-second-paused",
            "subscription_preapproval",
            "updated",
            secondCheckout.ProviderPreapprovalId,
            SignWebhook(secret, secondCheckout.ProviderPreapprovalId, "req-8", ts),
            "req-8"));

        await using (var db = await factory.CreateDbContextAsync())
        {
            var biz = await db.Businesses.SingleAsync(b => b.Id == reg.Business.Id);
            Assert.Equal(SubscriptionStatus.PastDue, biz.SubscriptionStatus);
            biz.CurrentPeriodEndsAtUtc = now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        // Cancel when period already expired -> Suspended
        fakeClient.Preapprovals[secondCheckout.ProviderPreapprovalId] = fakeClient.Preapprovals[secondCheckout.ProviderPreapprovalId] with
        {
            Status = "cancelled",
            LastModifiedUtc = now.AddMinutes(9)
        };
        await service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
            "evt-second-cancelled",
            "subscription_preapproval",
            "updated",
            secondCheckout.ProviderPreapprovalId,
            SignWebhook(secret, secondCheckout.ProviderPreapprovalId, "req-9", ts),
            "req-9"));

        await using (var db = await factory.CreateDbContextAsync())
        {
            var biz = await db.Businesses.SingleAsync(b => b.Id == reg.Business.Id);
            Assert.Equal(SubscriptionStatus.Suspended, biz.SubscriptionStatus);
        }
    }

    [Fact]
    public async Task UpgradeToSalon_CancelsReplacedAgreementInMercadoPago_RetriesFailures_AndNeverRestoresTheOldPlan()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var now = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        var ts = new DateTimeOffset(now).ToUnixTimeSeconds();
        const string secret = "whsec_test_12345";

        var reg = await new TenantRegistrationService(factory).RegisterBusinessAsync(
            "Bodegón Sur", "bodegon-sur", "dueno", "Secreta123", planTier: PlanTier.Local);
        var fakeClient = new FakeMercadoPagoClient { UtcNowProvider = () => now };
        var service = new BillingSubscriptionService(
            factory,
            Options.Create(EnabledOptions(secret)),
            fakeClient,
            NullLogger<BillingSubscriptionService>.Instance,
            isPostgresConfigured: true,
            utcNowProvider: () => now);

        async Task<CheckoutStartResult> CheckoutAsync(PlanTier tier, decimal amount)
        {
            var checkout = await service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, tier, BillingCycle.Monthly, "sur@bodegon.com");
            fakeClient.Preapprovals[checkout.ProviderPreapprovalId] = new MercadoPagoPreapprovalSnapshot(
                checkout.ProviderPreapprovalId, "authorized", checkout.ExternalReference, "sur@bodegon.com", amount, "ARS", now.AddMonths(1), now);
            return checkout;
        }

        Task<BillingWebhookResult> NotifyAsync(string eventId, string preapprovalId, CancellationToken cancellationToken = default)
            => service.ProcessMercadoPagoWebhookAsync(new MercadoPagoWebhookRequest(
                eventId, "subscription_preapproval", "updated", preapprovalId, SignWebhook(secret, preapprovalId, eventId, ts), eventId), cancellationToken);

        async Task AssertSalonActiveAsync(bool oldAgreementCancelled)
        {
            await using var db = await factory.CreateDbContextAsync();
            Assert.Equal(PlanTier.Salon, (await db.Businesses.SingleAsync(b => b.Id == reg.Business.Id)).PlanTier);
            var old = await db.BusinessSubscriptions.SingleAsync(s => s.PlanTier == PlanTier.Local);
            Assert.Equal(BillingSubscriptionState.Superseded, old.State);
            Assert.Equal(oldAgreementCancelled, old.CancelledAtUtc.HasValue);
            var salon = await db.BusinessSubscriptions.SingleAsync(s => s.PlanTier == PlanTier.Salon);
            Assert.Equal(BillingSubscriptionState.Authorized, salon.State);
            Assert.Equal(34900m, salon.AmountArs);
        }

        var local = await CheckoutAsync(PlanTier.Local, 19900m);
        Assert.Equal(BillingWebhookOutcome.Processed, (await NotifyAsync("evt-local", local.ProviderPreapprovalId)).Outcome);
        Assert.Empty(fakeClient.CancelledIds);

        // The return page activates Salón even if Mercado Pago refuses to cancel the old agreement.
        var salonCheckout = await CheckoutAsync(PlanTier.Salon, 34900m);
        fakeClient.RejectCancelIds.Add(local.ProviderPreapprovalId);
        Assert.True((await service.ReconcileReturnAsync(reg.Business.Id, salonCheckout.ExternalReference, null)).Updated);
        await AssertSalonActiveAsync(oldAgreementCancelled: false);

        // The webhook asks for a retry until the cancellation goes through.
        Assert.Equal(BillingWebhookOutcome.TransientFailure, (await NotifyAsync("evt-salon", salonCheckout.ProviderPreapprovalId)).Outcome);

        // A late notification for the old agreement neither restores Local nor cancels Salón.
        Assert.Equal(BillingWebhookOutcome.TransientFailure, (await NotifyAsync("evt-local-late", local.ProviderPreapprovalId)).Outcome);
        await AssertSalonActiveAsync(oldAgreementCancelled: false);

        // An interrupted webhook stays retryable instead of counting as processed.
        fakeClient.RejectCancelIds.Clear();
        using (var interrupted = new CancellationTokenSource())
        {
            fakeClient.BeforeCancel = interrupted.Cancel;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                NotifyAsync("evt-salon", salonCheckout.ProviderPreapprovalId, interrupted.Token));
            fakeClient.BeforeCancel = null;
        }
        await AssertSalonActiveAsync(oldAgreementCancelled: false);

        Assert.Equal(BillingWebhookOutcome.Processed, (await NotifyAsync("evt-salon", salonCheckout.ProviderPreapprovalId)).Outcome);
        Assert.Equal(new[] { local.ProviderPreapprovalId }, fakeClient.CancelledIds);
        await AssertSalonActiveAsync(oldAgreementCancelled: true);

        // Already cancelled in Mercado Pago: the rejection counts as done.
        fakeClient.RejectCancelIds.Add(salonCheckout.ProviderPreapprovalId);
        var recetas = await service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, PlanTier.Recetas, BillingCycle.Monthly, "sur@bodegon.com");
        fakeClient.Preapprovals[recetas.ProviderPreapprovalId] = new MercadoPagoPreapprovalSnapshot(
            recetas.ProviderPreapprovalId, "authorized", recetas.ExternalReference, "sur@bodegon.com", 6900m, "ARS", now.AddMonths(1), now);
        fakeClient.Preapprovals[salonCheckout.ProviderPreapprovalId] =
            fakeClient.Preapprovals[salonCheckout.ProviderPreapprovalId] with { Status = "cancelled" };
        Assert.Equal(BillingWebhookOutcome.Processed, (await NotifyAsync("evt-recetas", recetas.ProviderPreapprovalId)).Outcome);
        Assert.Equal(new[] { local.ProviderPreapprovalId }, fakeClient.CancelledIds);
    }

    [Fact]
    public void PlanChangeCredit_ConvertsUnusedMoneyIntoTimeOnTheNewPlan()
    {
        var now = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);

        // 15 of 30 days unused.
        var half = PlanChangeCredit.FromUnusedTime(19900m, now.AddDays(-15), now.AddDays(15), now);
        Assert.Equal(9950m, half.AmountArs);

        // 9950 / 34900 of a 31-day month.
        var salonDays = (half.ResolveFirstDebitUtc(PlanTier.Salon, BillingCycle.Monthly, now)!.Value - now).TotalDays;
        Assert.Equal(31d * 9950d / 34900d, salonDays, 3);

        Assert.Equal(PlanChangeCredit.None, PlanChangeCredit.FromUnusedTime(19900m, now.AddDays(-31), now, now));
        Assert.Null(PlanChangeCredit.None.ResolveFirstDebitUtc(PlanTier.Salon, BillingCycle.Monthly, now));

        var trial = new PlanChangeCredit(0m, now.AddDays(10));
        Assert.Equal(now.AddDays(10), trial.ResolveFirstDebitUtc(PlanTier.Salon, BillingCycle.Annual, now));
    }

    [Fact]
    public async Task PlanChange_CreditsWhatWasPaidAndNotUsed_KeepsItAcrossChanges_AndNeverInventsIt()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var now = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        var requests = new List<MercadoPagoCreatePreapprovalRequest>();
        var fakeClient = new FakeMercadoPagoClient();
        fakeClient.OnCreate = request =>
        {
            requests.Add(request);
            var id = $"pre-{requests.Count}";
            fakeClient.Preapprovals[id] = new MercadoPagoPreapprovalSnapshot(
                id, "authorized", request.ExternalReference, request.PayerEmail, request.TransactionAmount, "ARS", request.StartDateUtc, now);
            return new MercadoPagoPreapprovalResult(id, "pending", "https://mp.test/" + id, request.StartDateUtc, now);
        };
        var service = new BillingSubscriptionService(
            factory,
            Options.Create(EnabledOptions()),
            fakeClient,
            NullLogger<BillingSubscriptionService>.Instance,
            isPostgresConfigured: true,
            utcNowProvider: () => now);

        var reg = await new TenantRegistrationService(factory).RegisterBusinessAsync(
            "Bodegón Este", "bodegon-este", "dueno", "Secreta123", planTier: PlanTier.Local);
        var trialEnd = new DateTime(2026, 12, 31, 15, 0, 0, DateTimeKind.Utc);
        await using (var db = await factory.CreateDbContextAsync())
        {
            (await db.Businesses.SingleAsync(b => b.Id == reg.Business.Id)).TrialEndsAtUtc = trialEnd;
            await db.SaveChangesAsync();
        }

        async Task<string> ChangeToAsync(PlanTier tier, BillingCycle cycle)
        {
            var checkout = await service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, tier, cycle, "este@bodegon.com");
            Assert.True((await service.ReconcileReturnAsync(reg.Business.Id, checkout.ExternalReference, null)).Updated);
            return checkout.ProviderPreapprovalId;
        }

        // Authorized during the trial and never charged: changing plan keeps the trial end and gives no money.
        await ChangeToAsync(PlanTier.Local, BillingCycle.Monthly);
        now = now.AddDays(5);
        Assert.Equal(new PlanChangeCredit(0m, trialEnd), await service.GetPlanChangeCreditAsync(reg.Business.Id));
        var annualId = await ChangeToAsync(PlanTier.Local, BillingCycle.Annual);
        Assert.Equal(trialEnd, requests[^1].StartDateUtc);

        // The annual plan is charged at the trial end. Mercado Pago has to be readable to change plan.
        now = trialEnd.AddDays(73);
        fakeClient.ThrowTransientOnPreapprovalIds.Add(annualId);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, PlanTier.Salon, BillingCycle.Annual, "este@bodegon.com"));
        fakeClient.ThrowTransientOnPreapprovalIds.Clear();

        // 73 of 365 days used: 4/5 of $190.800 is left, which covers 152640/334800 of a Salón year (366 days, 2028 is a leap year).
        fakeClient.Preapprovals[annualId] = fakeClient.Preapprovals[annualId] with { LastChargedAmount = 190800m, LastChargedAtUtc = trialEnd };
        await ChangeToAsync(PlanTier.Salon, BillingCycle.Annual);
        var changedAt = now;
        var salonStart = requests[^1].StartDateUtc!.Value;
        Assert.Equal(366d * 152640d / 334800d, (salonStart - changedAt).TotalDays, 2);
        await using (var db = await factory.CreateDbContextAsync())
        {
            var business = await db.Businesses.SingleAsync(b => b.Id == reg.Business.Id);
            Assert.Equal(PlanTier.Salon, business.PlanTier);
            Assert.Equal(salonStart, business.CurrentPeriodEndsAtUtc);
            Assert.Equal(152640m, (await db.BusinessSubscriptions.SingleAsync(s => s.PlanTier == PlanTier.Salon)).CreditArs);
        }

        // Halfway through the credited time, half of the credit is left for the next change.
        now = changedAt.AddTicks((salonStart - changedAt).Ticks / 2);
        Assert.Equal(76320m, (await service.GetPlanChangeCreditAsync(reg.Business.Id)).AmountArs);

        // More than two years of the cheapest plan is more than Mercado Pago can schedule.
        now = changedAt;
        var tooLong = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, PlanTier.Recetas, BillingCycle.Annual, "este@bodegon.com"));
        Assert.Contains("dos años", tooLong.Message);
    }

    [Fact]
    public async Task CancellingPendingCheckout_PreservesActiveTrial_AndWebhookEndpointMapsStatusCodes()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var now = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
        var ts = new DateTimeOffset(now).ToUnixTimeSeconds();
        const string secret = "whsec_test_12345";

        var registration = new TenantRegistrationService(factory);
        var reg = await registration.RegisterBusinessAsync("Trial Café", "trial-cafe", "dueno", "Secreta123", "Dueño", TaxCondition.Monotributista);

        var fakeClient = new FakeMercadoPagoClient { UtcNowProvider = () => now };
        var service = new BillingSubscriptionService(
            factory,
            Options.Create(EnabledOptions(secret)),
            fakeClient,
            NullLogger<BillingSubscriptionService>.Instance,
            isPostgresConfigured: true,
            utcNowProvider: () => now);

        var pending = await service.StartCheckoutAsync(reg.Business.Id, reg.Owner.Id, PlanTier.Local, BillingCycle.Monthly, "trial@cafe.com");
        await service.CancelSubscriptionAsync(reg.Business.Id, reg.Owner.Id, pending.SubscriptionId);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var biz = await db.Businesses.SingleAsync(b => b.Id == reg.Business.Id);
            Assert.Equal(SubscriptionStatus.Trial, biz.SubscriptionStatus);
            Assert.NotNull(biz.TrialEndsAtUtc);
        }

        // Invalid signature -> 401
        var badSigContext = new DefaultHttpContext();
        badSigContext.Request.Headers["x-signature"] = $"ts={ts},v1=0000";
        badSigContext.Request.Headers["x-request-id"] = "req-http-1";
        badSigContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"id":"evt-http-1","type":"subscription_preapproval","data":{"id":"unknown"}}"""));
        var badSigResult = await BillingEndpoints.HandleMercadoPagoWebhookAsync(badSigContext, service, CancellationToken.None);
        Assert.Equal(StatusCodes.Status401Unauthorized, ((IStatusCodeHttpResult)badSigResult).StatusCode);

        // Valid signature for unknown subscription -> 200 OK (ignored)
        var okIgnoredContext = new DefaultHttpContext();
        okIgnoredContext.Request.Headers["x-signature"] = SignWebhook(secret, "unknown", "req-http-2", ts);
        okIgnoredContext.Request.Headers["x-request-id"] = "req-http-2";
        okIgnoredContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"id":"evt-http-2","type":"subscription_preapproval","data":{"id":"unknown"}}"""));
        var okIgnoredResult = await BillingEndpoints.HandleMercadoPagoWebhookAsync(okIgnoredContext, service, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, ((IStatusCodeHttpResult)okIgnoredResult).StatusCode);
    }

    [Fact]
    public async Task BillingService_EnforcesRbac_CrossTenantIsolation_AndRefreshesAuthPlanContext()
    {
        var (connection, factory) = await CreateMigratedFactoryAsync();
        await using var _ = connection;

        var tenantUsers = new TenantUserService(factory);
        var registration = new TenantRegistrationService(factory);
        var sessionStore = new PostgresAuthSessionStore(factory, tenantUsers);
        var legacyStorage = DataStorageService.CreatePostgresBacked();

        var regA = await registration.RegisterBusinessAsync("Local A", "local-a", "owner_a", "Secreta123", "A", TaxCondition.Monotributista);
        var regB = await registration.RegisterBusinessAsync("Local B", "local-b", "owner_b", "Secreta123", "B", TaxCondition.Monotributista);
        await tenantUsers.CreateUserAsync(regA.Business.Id, "encargado_a", "Secreta123", UserRole.Manager, "Encargado", regA.MainBranch.Id, actor: regA.Owner);

        var fakeClient = new FakeMercadoPagoClient();
        var subService = new BillingSubscriptionService(
            factory,
            Options.Create(EnabledOptions()),
            fakeClient,
            NullLogger<BillingSubscriptionService>.Instance,
            isPostgresConfigured: true);

        // Manager cannot access billing.
        var managerAuth = new AuthService(legacyStorage, sessionStore);
        Assert.True(managerAuth.Login("local-a", "encargado_a", "Secreta123"));
        var managerBilling = new BillingService(managerAuth, subService);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => managerBilling.GetOverviewAsync());

        // Owner A starts checkout and Owner B cannot cancel Owner A's subscription.
        var ownerAAuth = new AuthService(legacyStorage, sessionStore);
        Assert.True(ownerAAuth.Login("local-a", "owner_a", "Secreta123"));
        var ownerABilling = new BillingService(ownerAAuth, subService);
        var planA = new PlanAccessService(ownerAAuth);
        Assert.False(planA.CanAccess(AppModule.PosAndCash));

        var checkoutA = await ownerABilling.StartCheckoutAsync(PlanTier.Local, BillingCycle.Monthly, "a@local.com");

        var ownerBAuth = new AuthService(legacyStorage, sessionStore);
        Assert.True(ownerBAuth.Login("local-b", "owner_b", "Secreta123"));
        var ownerBBilling = new BillingService(ownerBAuth, subService);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ownerBBilling.CancelSubscriptionAsync(checkoutA.SubscriptionId));

        // Return reconciliation activates Local for A and refreshes AuthService context immediately.
        fakeClient.Preapprovals[checkoutA.ProviderPreapprovalId] = new MercadoPagoPreapprovalSnapshot(
            checkoutA.ProviderPreapprovalId,
            "authorized",
            checkoutA.ExternalReference,
            "a@local.com",
            19900m,
            "ARS",
            DateTime.UtcNow.AddMonths(1),
            DateTime.UtcNow);

        var reconciled = await ownerABilling.ReconcileReturnAsync(checkoutA.ExternalReference, checkoutA.ProviderPreapprovalId);
        Assert.True(reconciled.Updated);
        Assert.Equal(BillingSubscriptionState.Authorized, reconciled.State);
        Assert.True(planA.CanAccess(AppModule.PosAndCash));
    }
}
