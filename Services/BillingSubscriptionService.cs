using System.Net.Mail;
using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GastroApp.Services;

public sealed record BillingOverview(
    Business? Business,
    BusinessSubscription? CurrentSubscription,
    IReadOnlyList<BusinessSubscription> RecentSubscriptions,
    bool IsPersistenceAvailable,
    bool IsBillingEnabled,
    bool IsCheckoutConfigured,
    string SupportContactUrl);

public sealed record CheckoutStartResult(
    int SubscriptionId,
    string ExternalReference,
    string ProviderPreapprovalId,
    string CheckoutUrl);

public sealed record BillingReconcileResult(
    bool Updated,
    BillingSubscriptionState? State,
    string Message);

public sealed record MercadoPagoWebhookRequest(
    string? NotificationId,
    string? EventType,
    string? Action,
    string? ResourceId,
    string? XSignatureHeader,
    string? XRequestId);

public enum BillingWebhookOutcome
{
    Processed = 0,
    Duplicate = 1,
    Ignored = 2,
    InvalidSignature = 3,
    BadRequest = 4,
    Disabled = 5,
    Misconfigured = 6,
    PersistenceUnavailable = 7,
    TransientFailure = 8
}

public sealed record BillingWebhookResult(
    BillingWebhookOutcome Outcome,
    string Message,
    int? BusinessId = null);

/// <summary>Singleton billing orchestrator managing Mercado Pago Preapproval subscriptions and signed webhooks.</summary>
public class BillingSubscriptionService
{
    private readonly IDbContextFactory<GastroDbContext> _dbFactory;
    private readonly IOptions<MercadoPagoBillingOptions> _options;
    private readonly IMercadoPagoClient _mercadoPagoClient;
    private readonly ILogger<BillingSubscriptionService> _logger;
    private readonly DemoModeService? _demoMode;
    private readonly bool _isPostgresConfigured;
    private readonly Func<DateTime> _utcNow;

    public BillingSubscriptionService(
        IDbContextFactory<GastroDbContext> dbFactory,
        IOptions<MercadoPagoBillingOptions> options,
        IMercadoPagoClient mercadoPagoClient,
        ILogger<BillingSubscriptionService> logger,
        bool isPostgresConfigured = true,
        Func<DateTime>? utcNowProvider = null,
        DemoModeService? demoMode = null)
    {
        _dbFactory = dbFactory;
        _options = options;
        _mercadoPagoClient = mercadoPagoClient;
        _logger = logger;
        _demoMode = demoMode;
        _isPostgresConfigured = isPostgresConfigured;
        _utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
    }

    private void EnsureNotDemoBusiness(Business? business)
    {
        if (_demoMode?.IsDemoBusiness(business) == true)
        {
            throw new InvalidOperationException(
                "En el modo demo no se procesan cobros reales. Creá tu negocio gratis por 30 días para activar un plan.");
        }
    }

    public async Task<BillingOverview> GetOverviewAsync(int businessId, CancellationToken cancellationToken = default)
    {
        var opts = _options.Value;
        if (!_isPostgresConfigured || businessId <= 0)
        {
            return new BillingOverview(
                null,
                null,
                Array.Empty<BusinessSubscription>(),
                _isPostgresConfigured,
                opts.Enabled,
                opts.IsConfiguredForCheckout,
                opts.SupportContactUrl);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var business = await db.Businesses
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == businessId, cancellationToken)
            .ConfigureAwait(false);

        var recent = await db.BusinessSubscriptions
            .AsNoTracking()
            .Where(s => s.BusinessId == businessId)
            .OrderByDescending(s => s.CreatedAtUtc)
            .ThenByDescending(s => s.Id)
            .Take(10)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var current = recent.FirstOrDefault(s =>
            s.State is BillingSubscriptionState.Authorized or BillingSubscriptionState.Paused)
            ?? recent.FirstOrDefault(s => s.State == BillingSubscriptionState.Pending)
            ?? recent.FirstOrDefault();

        return new BillingOverview(
            business,
            current,
            recent,
            true,
            opts.Enabled,
            opts.IsConfiguredForCheckout,
            opts.SupportContactUrl);
    }

    public async Task<CheckoutStartResult> StartCheckoutAsync(
        int businessId,
        int actorUserId,
        PlanTier targetTier,
        BillingCycle cycle,
        string payerEmail,
        CancellationToken cancellationToken = default)
    {
        if (!_isPostgresConfigured)
        {
            throw new InvalidOperationException("La facturación online requiere PostgreSQL configurado.");
        }

        var opts = _options.Value;
        if (!opts.Enabled)
        {
            throw new InvalidOperationException("El cobro online con Mercado Pago está desactivado en este entorno.");
        }

        if (!opts.IsConfiguredForCheckout)
        {
            throw new InvalidOperationException("Falta configurar las credenciales o la URL base de Mercado Pago.");
        }

        if (!Enum.IsDefined(targetTier))
        {
            throw new InvalidOperationException("Plan comercial inválido.");
        }

        if (!Enum.IsDefined(cycle))
        {
            throw new InvalidOperationException("Ciclo de facturación inválido.");
        }

        var plan = BillingPlanCatalog.Get(targetTier);
        if (!plan.IsAvailableForCheckout)
        {
            throw new InvalidOperationException($"El plan {plan.Name} estará disponible próximamente.");
        }

        var normalizedEmail = ValidateEmail(payerEmail);
        var amountArs = BillingPlanCatalog.GetAmountArs(targetTier, cycle);
        var frequency = BillingPlanCatalog.GetFrequencyMonths(cycle);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var business = await db.Businesses
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == businessId, cancellationToken)
            .ConfigureAwait(false);

        if (business == null || !business.IsActive)
        {
            throw new InvalidOperationException("Tu negocio no se encuentra activo.");
        }

        EnsureNotDemoBusiness(business);

        var alreadyAuthorized = await db.BusinessSubscriptions
            .AsNoTracking()
            .AnyAsync(
                s => s.BusinessId == businessId &&
                     s.State == BillingSubscriptionState.Authorized &&
                     s.PlanTier == targetTier &&
                     s.BillingCycle == cycle,
                cancellationToken)
            .ConfigureAwait(false);

        if (alreadyAuthorized)
        {
            throw new InvalidOperationException("Tu negocio ya tiene una suscripción activa para ese plan y ciclo.");
        }

        var now = _utcNow();
        var credit = await ResolvePlanChangeCreditAsync(db, business, now, cancellationToken).ConfigureAwait(false);
        var firstDebitUtc = credit.ResolveFirstDebitUtc(targetTier, cycle, now);
        if (PlanChangeCredit.IsBeyondProviderLimit(firstDebitUtc, now))
        {
            throw new InvalidOperationException(
                "Tu saldo a favor cubre más de dos años de ese plan y Mercado Pago no permite programar el cobro tan adelante. Elegí otro plan o escribinos.");
        }

        var externalReference = $"mandil-biz-{businessId}-{Guid.NewGuid():N}";
        var backUrl = $"{opts.AppBaseUrl.TrimEnd('/')}/settings/billing?checkout=return&ref={Uri.EscapeDataString(externalReference)}";

        var subscription = new BusinessSubscription
        {
            BusinessId = businessId,
            Provider = "mercadopago",
            PlanTier = targetTier,
            BillingCycle = cycle,
            AmountArs = amountArs,
            Currency = "ARS",
            ExternalReference = externalReference,
            ProviderPayerEmail = normalizedEmail,
            FirstDebitAtUtc = firstDebitUtc,
            CreditArs = firstDebitUtc.HasValue ? credit.AmountArs : 0m,
            State = BillingSubscriptionState.Pending,
            CreatedByUserId = actorUserId > 0 ? actorUserId : null,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        db.BusinessSubscriptions.Add(subscription);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var mpResult = await _mercadoPagoClient.CreatePreapprovalAsync(
                new MercadoPagoCreatePreapprovalRequest(
                    Reason: $"Mandil - {plan.Name} ({BillingPlanCatalog.GetCycleLabel(cycle)})",
                    ExternalReference: externalReference,
                    PayerEmail: normalizedEmail,
                    TransactionAmount: amountArs,
                    CurrencyId: "ARS",
                    Frequency: frequency,
                    FrequencyType: "months",
                    BackUrl: backUrl,
                    IdempotencyKey: externalReference,
                    StartDateUtc: firstDebitUtc),
                cancellationToken).ConfigureAwait(false);

            var updatedAt = _utcNow();
            subscription.ProviderPreapprovalId = mpResult.Id;
            subscription.CheckoutUrl = mpResult.InitPoint;
            subscription.ProviderRawStatus = mpResult.Status;
            subscription.NextPaymentDateUtc = mpResult.NextPaymentDateUtc ?? firstDebitUtc;
            subscription.ProviderLastModifiedUtc = mpResult.LastModifiedUtc;
            subscription.UpdatedAtUtc = updatedAt;

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return new CheckoutStartResult(
                subscription.Id,
                externalReference,
                mpResult.Id,
                mpResult.InitPoint);
        }
        catch (Exception ex)
        {
            var failedAt = _utcNow();
            subscription.State = BillingSubscriptionState.Cancelled;
            subscription.ProviderRawStatus = "checkout_error";
            subscription.CancelledAtUtc = failedAt;
            subscription.UpdatedAtUtc = failedAt;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (ex is InvalidOperationException)
            {
                throw;
            }

            _logger.LogWarning(ex, "Mercado Pago checkout failed for business {BusinessId}.", businessId);
            throw new InvalidOperationException("No pudimos iniciar el checkout en Mercado Pago. Intentá nuevamente.");
        }
    }

    public async Task<BusinessSubscription> CancelSubscriptionAsync(
        int businessId,
        int actorUserId,
        int subscriptionId,
        CancellationToken cancellationToken = default)
    {
        if (!_isPostgresConfigured)
        {
            throw new InvalidOperationException("La facturación online requiere PostgreSQL configurado.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var business = await db.Businesses
            .FirstOrDefaultAsync(b => b.Id == businessId, cancellationToken)
            .ConfigureAwait(false);
        EnsureNotDemoBusiness(business);

        var subscription = await db.BusinessSubscriptions
            .FirstOrDefaultAsync(s => s.Id == subscriptionId && s.BusinessId == businessId, cancellationToken)
            .ConfigureAwait(false);

        if (subscription == null)
        {
            throw new InvalidOperationException("No encontramos esa suscripción para tu negocio.");
        }

        if (subscription.State is not (BillingSubscriptionState.Pending or BillingSubscriptionState.Authorized or BillingSubscriptionState.Paused))
        {
            throw new InvalidOperationException("La suscripción ya no admite cancelación.");
        }

        var opts = _options.Value;
        if (opts.IsConfiguredForCheckout && !string.IsNullOrWhiteSpace(subscription.ProviderPreapprovalId))
        {
            await _mercadoPagoClient.CancelPreapprovalAsync(subscription.ProviderPreapprovalId, cancellationToken)
                .ConfigureAwait(false);
        }

        var now = _utcNow();
        var wasPendingOnly = subscription.State == BillingSubscriptionState.Pending;

        subscription.State = BillingSubscriptionState.Cancelled;
        subscription.ProviderRawStatus = "cancelled";
        subscription.CancelledAtUtc = now;
        subscription.UpdatedAtUtc = now;

        if (!wasPendingOnly)
        {
            var hasOtherAuthorized = await db.BusinessSubscriptions
                .AsNoTracking()
                .AnyAsync(
                    s => s.BusinessId == businessId &&
                         s.Id != subscription.Id &&
                         s.State == BillingSubscriptionState.Authorized,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!hasOtherAuthorized)
            {
                if (business != null)
                {
                    ApplyCancelledStatusToBusiness(business, now);
                }
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "Business {BusinessId} subscription {SubscriptionId} cancelled by user {UserId}.",
            businessId,
            subscriptionId,
            actorUserId);

        return subscription;
    }

    public async Task<BillingReconcileResult> ReconcileReturnAsync(
        int businessId,
        string? externalReference,
        string? preapprovalId,
        CancellationToken cancellationToken = default)
    {
        var opts = _options.Value;
        if (!_isPostgresConfigured || !opts.IsConfiguredForCheckout)
        {
            return new BillingReconcileResult(false, null, "El cobro online con Mercado Pago está desactivado.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var business = await db.Businesses
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == businessId, cancellationToken)
            .ConfigureAwait(false);
        EnsureNotDemoBusiness(business);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        BusinessSubscription? subscription = null;
        if (!string.IsNullOrWhiteSpace(externalReference))
        {
            var trimmedRef = externalReference.Trim();
            subscription = await db.BusinessSubscriptions
                .FirstOrDefaultAsync(s => s.BusinessId == businessId && s.ExternalReference == trimmedRef, cancellationToken)
                .ConfigureAwait(false);
        }

        if (subscription == null && !string.IsNullOrWhiteSpace(preapprovalId))
        {
            var trimmedPreapprovalId = preapprovalId.Trim();
            subscription = await db.BusinessSubscriptions
                .FirstOrDefaultAsync(s => s.BusinessId == businessId && s.ProviderPreapprovalId == trimmedPreapprovalId, cancellationToken)
                .ConfigureAwait(false);
        }

        if (subscription == null)
        {
            subscription = await db.BusinessSubscriptions
                .Where(s => s.BusinessId == businessId && s.State == BillingSubscriptionState.Pending)
                .OrderByDescending(s => s.CreatedAtUtc)
                .ThenByDescending(s => s.Id)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        if (subscription == null || string.IsNullOrWhiteSpace(subscription.ProviderPreapprovalId))
        {
            return new BillingReconcileResult(false, subscription?.State, "No encontramos una suscripción pendiente para verificar.");
        }

        var snapshot = await _mercadoPagoClient.GetPreapprovalAsync(subscription.ProviderPreapprovalId, cancellationToken)
            .ConfigureAwait(false);

        if (snapshot == null)
        {
            return new BillingReconcileResult(false, subscription.State, "Mercado Pago todavía no devolvió información de la suscripción.");
        }

        var now = _utcNow();
        var (applied, detail) = await ApplyPreapprovalSnapshotAsync(db, subscription, snapshot, paymentStatus: null, now, cancellationToken)
            .ConfigureAwait(false);

        if (!applied)
        {
            return new BillingReconcileResult(false, subscription.State, detail ?? "No se aplicaron cambios.");
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await CancelSupersededAgreementsAsync(db, businessId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The plan is already active; the provider's webhook retries this cancellation.
            _logger.LogWarning(ex, "Could not cancel superseded subscriptions of business {BusinessId}.", businessId);
        }

        var message = subscription.State == BillingSubscriptionState.Authorized
            ? $"Plan {BillingPlanCatalog.Get(subscription.PlanTier).Name} activado correctamente."
            : "Estado de suscripción actualizado desde Mercado Pago.";

        return new BillingReconcileResult(true, subscription.State, message);
    }

    public async Task<BillingWebhookResult> ProcessMercadoPagoWebhookAsync(
        MercadoPagoWebhookRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!_isPostgresConfigured)
        {
            return new BillingWebhookResult(BillingWebhookOutcome.PersistenceUnavailable, "PostgreSQL no está configurado.");
        }

        var opts = _options.Value;
        if (!opts.Enabled)
        {
            return new BillingWebhookResult(BillingWebhookOutcome.Disabled, "Facturación Mercado Pago desactivada.");
        }

        if (!opts.IsConfiguredForWebhook)
        {
            return new BillingWebhookResult(BillingWebhookOutcome.Misconfigured, "Credenciales de webhook incompletas.");
        }

        var now = _utcNow();
        var signatureOk = MercadoPagoWebhookSignatureVerifier.Verify(
            opts.WebhookSecret,
            request.XSignatureHeader,
            request.XRequestId,
            request.ResourceId,
            opts.WebhookTimestampToleranceSeconds,
            now);

        if (!signatureOk)
        {
            return new BillingWebhookResult(BillingWebhookOutcome.InvalidSignature, "Firma x-signature inválida.");
        }

        if (string.IsNullOrWhiteSpace(request.EventType) || string.IsNullOrWhiteSpace(request.ResourceId))
        {
            return new BillingWebhookResult(BillingWebhookOutcome.BadRequest, "Falta el tipo o el identificador del recurso.");
        }

        var eventType = request.EventType.Trim().ToLowerInvariant();
        var resourceId = request.ResourceId.Trim();
        var dedupKey = BuildDeduplicationKey(request, eventType, resourceId);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var existingEvent = await db.BillingWebhookEvents
            .FirstOrDefaultAsync(e => e.DeduplicationKey == dedupKey, cancellationToken)
            .ConfigureAwait(false);

        if (existingEvent != null)
        {
            if (existingEvent.Status is BillingWebhookProcessingStatus.Processed or BillingWebhookProcessingStatus.Ignored)
            {
                return new BillingWebhookResult(BillingWebhookOutcome.Duplicate, "Notificación duplicada ignorada.", existingEvent.BusinessId);
            }

            existingEvent.Status = BillingWebhookProcessingStatus.Received;
            existingEvent.Detail = null;
            existingEvent.ProcessedAtUtc = null;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            existingEvent = new BillingWebhookEvent
            {
                Provider = "mercadopago",
                DeduplicationKey = dedupKey,
                EventType = eventType,
                Action = string.IsNullOrWhiteSpace(request.Action) ? null : request.Action.Trim(),
                ResourceId = resourceId,
                RequestId = string.IsNullOrWhiteSpace(request.XRequestId) ? null : request.XRequestId.Trim(),
                Status = BillingWebhookProcessingStatus.Received,
                ReceivedAtUtc = now
            };

            db.BillingWebhookEvents.Add(existingEvent);
            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException)
            {
                return new BillingWebhookResult(BillingWebhookOutcome.Duplicate, "Notificación concurrente duplicada.");
            }
        }

        try
        {
            MercadoPagoPreapprovalSnapshot? preapprovalSnapshot = null;
            string? paymentStatus = null;

            if (eventType is "subscription_preapproval" or "preapproval")
            {
                preapprovalSnapshot = await _mercadoPagoClient.GetPreapprovalAsync(resourceId, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (eventType is "subscription_authorized_payment" or "authorized_payment")
            {
                var authorizedPayment = await _mercadoPagoClient.GetAuthorizedPaymentAsync(resourceId, cancellationToken)
                    .ConfigureAwait(false);
                if (authorizedPayment != null && !string.IsNullOrWhiteSpace(authorizedPayment.PreapprovalId))
                {
                    paymentStatus = string.IsNullOrWhiteSpace(authorizedPayment.PaymentStatus)
                        ? authorizedPayment.Status
                        : authorizedPayment.PaymentStatus;
                    preapprovalSnapshot = await _mercadoPagoClient.GetPreapprovalAsync(authorizedPayment.PreapprovalId, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                existingEvent.Status = BillingWebhookProcessingStatus.Ignored;
                existingEvent.Detail = Truncate($"Tipo de evento no utilizado: {eventType}", 500);
                existingEvent.ProcessedAtUtc = _utcNow();
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return new BillingWebhookResult(BillingWebhookOutcome.Ignored, existingEvent.Detail);
            }

            if (preapprovalSnapshot == null)
            {
                existingEvent.Status = BillingWebhookProcessingStatus.Ignored;
                existingEvent.Detail = "El recurso consultado no existe en Mercado Pago.";
                existingEvent.ProcessedAtUtc = _utcNow();
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return new BillingWebhookResult(BillingWebhookOutcome.Ignored, existingEvent.Detail);
            }

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var subscription = await FindSubscriptionForSnapshotAsync(db, preapprovalSnapshot, cancellationToken)
                .ConfigureAwait(false);

            if (subscription == null)
            {
                existingEvent.Status = BillingWebhookProcessingStatus.Ignored;
                existingEvent.Detail = "No existe una suscripción local asociada.";
                existingEvent.ProcessedAtUtc = _utcNow();
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new BillingWebhookResult(BillingWebhookOutcome.Ignored, existingEvent.Detail);
            }

            var processedAt = _utcNow();
            var (applied, detail) = await ApplyPreapprovalSnapshotAsync(
                db,
                subscription,
                preapprovalSnapshot,
                paymentStatus,
                processedAt,
                cancellationToken).ConfigureAwait(false);

            existingEvent.BusinessId = subscription.BusinessId;

            if (!applied)
            {
                existingEvent.ProcessedAtUtc = processedAt;
                existingEvent.Status = BillingWebhookProcessingStatus.Ignored;
                existingEvent.Detail = Truncate(detail ?? "Notificación omitida.", 500);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new BillingWebhookResult(BillingWebhookOutcome.Ignored, existingEvent.Detail, subscription.BusinessId);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            // The event is only Processed once the provider confirms, so a failure or interruption here is retried on redelivery.
            await CancelSupersededAgreementsAsync(db, subscription.BusinessId, cancellationToken).ConfigureAwait(false);

            existingEvent.Status = BillingWebhookProcessingStatus.Processed;
            existingEvent.Detail = Truncate($"Estado aplicado: {subscription.State}", 500);
            existingEvent.ProcessedAtUtc = processedAt;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return new BillingWebhookResult(BillingWebhookOutcome.Processed, "Suscripción actualizada.", subscription.BusinessId);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Transient error processing Mercado Pago webhook {DeduplicationKey}.", dedupKey);
            existingEvent.Status = BillingWebhookProcessingStatus.Failed;
            existingEvent.Detail = Truncate(ex.Message, 500);
            existingEvent.ProcessedAtUtc = _utcNow();
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            return new BillingWebhookResult(BillingWebhookOutcome.TransientFailure, "Error transitorio al procesar la notificación.");
        }
    }

    private async Task<(bool Applied, string? Detail)> ApplyPreapprovalSnapshotAsync(
        GastroDbContext db,
        BusinessSubscription subscription,
        MercadoPagoPreapprovalSnapshot snapshot,
        string? paymentStatus,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.CurrencyId) &&
            !snapshot.CurrencyId.Trim().Equals(subscription.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Moneda incompatible: {snapshot.CurrencyId}");
        }

        if (snapshot.TransactionAmount.HasValue && snapshot.TransactionAmount.Value != subscription.AmountArs)
        {
            return (false, $"Monto incompatible: esperado {subscription.AmountArs}, recibido {snapshot.TransactionAmount.Value}");
        }

        if (snapshot.LastModifiedUtc.HasValue &&
            subscription.ProviderLastModifiedUtc.HasValue &&
            snapshot.LastModifiedUtc.Value < subscription.ProviderLastModifiedUtc.Value)
        {
            return (false, "Notificación desactualizada (fuera de orden).");
        }

        subscription.ProviderPreapprovalId ??= snapshot.Id;
        if (!string.IsNullOrWhiteSpace(snapshot.PayerEmail))
        {
            subscription.ProviderPayerEmail = snapshot.PayerEmail.Trim();
        }

        var normalizedStatus = (snapshot.Status ?? string.Empty).Trim().ToLowerInvariant();
        var normalizedPaymentStatus = (paymentStatus ?? string.Empty).Trim().ToLowerInvariant();
        subscription.ProviderRawStatus = string.IsNullOrWhiteSpace(normalizedPaymentStatus)
            ? normalizedStatus
            : $"{normalizedStatus}:{normalizedPaymentStatus}";
        subscription.NextPaymentDateUtc = snapshot.NextPaymentDateUtc ?? subscription.NextPaymentDateUtc;
        subscription.ProviderLastModifiedUtc = snapshot.LastModifiedUtc ?? subscription.ProviderLastModifiedUtc;
        subscription.UpdatedAtUtc = utcNow;

        var business = await db.Businesses
            .FirstOrDefaultAsync(b => b.Id == subscription.BusinessId, cancellationToken)
            .ConfigureAwait(false);

        var isPaymentFailed = normalizedPaymentStatus is "rejected" or "cancelled" or "charged_back" or "refunded";
        if (isPaymentFailed)
        {
            if (subscription.State == BillingSubscriptionState.Superseded)
            {
                return (true, null);
            }

            subscription.State = BillingSubscriptionState.PaymentFailed;
            if (business != null)
            {
                var hasOtherActive = await HasOtherAuthorizedSubscriptionAsync(db, subscription, cancellationToken).ConfigureAwait(false);
                if (!hasOtherActive)
                {
                    business.SubscriptionStatus = SubscriptionStatus.PastDue;
                }
            }
            return (true, null);
        }

        switch (normalizedStatus)
        {
            case "authorized":
                if (subscription.State == BillingSubscriptionState.Superseded)
                {
                    // Late news about a replaced agreement must not bring the old plan back.
                    return (true, null);
                }

                var periodEnd = snapshot.NextPaymentDateUtc.HasValue && snapshot.NextPaymentDateUtc.Value > utcNow
                    ? snapshot.NextPaymentDateUtc.Value
                    : BillingPlanCatalog.ComputePeriodEndUtc(utcNow, subscription.BillingCycle);

                subscription.State = BillingSubscriptionState.Authorized;
                subscription.CurrentPeriodEndsAtUtc = periodEnd;
                subscription.NextPaymentDateUtc ??= periodEnd;

                // Supersede prior subscriptions the provider may still charge for the same business when upgrading or switching cycle.
                var others = await db.BusinessSubscriptions
                    .Where(s => s.BusinessId == subscription.BusinessId &&
                                s.Id != subscription.Id &&
                                (s.State == BillingSubscriptionState.Authorized ||
                                 s.State == BillingSubscriptionState.Paused ||
                                 s.State == BillingSubscriptionState.PaymentFailed))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                foreach (var prior in others)
                {
                    prior.State = BillingSubscriptionState.Superseded;
                    prior.UpdatedAtUtc = utcNow;
                }

                if (business != null)
                {
                    business.PlanTier = subscription.PlanTier;
                    business.SubscriptionStatus = SubscriptionStatus.Active;
                    business.TrialEndsAtUtc = null;
                    business.CurrentPeriodEndsAtUtc = periodEnd;
                }
                return (true, null);

            case "paused":
                if (subscription.State != BillingSubscriptionState.Superseded)
                {
                    subscription.State = BillingSubscriptionState.Paused;
                    if (business != null && !await HasOtherAuthorizedSubscriptionAsync(db, subscription, cancellationToken).ConfigureAwait(false))
                    {
                        business.SubscriptionStatus = SubscriptionStatus.PastDue;
                    }
                }
                return (true, null);

            case "cancelled":
                var wasPending = subscription.State == BillingSubscriptionState.Pending;
                var wasSuperseded = subscription.State == BillingSubscriptionState.Superseded;
                subscription.State = BillingSubscriptionState.Cancelled;
                subscription.CancelledAtUtc ??= utcNow;

                if (!wasSuperseded && !wasPending && business != null &&
                    !await HasOtherAuthorizedSubscriptionAsync(db, subscription, cancellationToken).ConfigureAwait(false))
                {
                    ApplyCancelledStatusToBusiness(business, utcNow);
                }
                return (true, null);

            case "pending":
                if (subscription.State == BillingSubscriptionState.Pending)
                {
                    subscription.State = BillingSubscriptionState.Pending;
                }
                return (true, null);

            default:
                return (false, $"Estado de preapproval no reconocido: {normalizedStatus}");
        }
    }

    /// <summary>
    /// Stops the provider from charging agreements that a newer plan or cycle replaced.
    /// <see cref="BusinessSubscription.CancelledAtUtc"/> stays empty until the provider confirms, so failures are retried.
    /// </summary>
    private async Task CancelSupersededAgreementsAsync(
        GastroDbContext db,
        int businessId,
        CancellationToken cancellationToken)
    {
        var superseded = await db.BusinessSubscriptions
            .Where(s => s.BusinessId == businessId &&
                        s.State == BillingSubscriptionState.Superseded &&
                        s.ProviderPreapprovalId != null &&
                        s.CancelledAtUtc == null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var subscription in superseded)
        {
            await EnsureAgreementCancelledAsync(subscription.ProviderPreapprovalId!, cancellationToken).ConfigureAwait(false);

            var cancelledAt = _utcNow();
            subscription.ProviderRawStatus = "cancelled";
            subscription.CancelledAtUtc = cancelledAt;
            subscription.UpdatedAtUtc = cancelledAt;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnsureAgreementCancelledAsync(string preapprovalId, CancellationToken cancellationToken)
    {
        try
        {
            await _mercadoPagoClient.CancelPreapprovalAsync(preapprovalId, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // The provider also rejects cancelling an agreement that is already cancelled.
            var snapshot = await _mercadoPagoClient.GetPreapprovalAsync(preapprovalId, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(snapshot?.Status?.Trim(), "cancelled", StringComparison.OrdinalIgnoreCase))
            {
                throw;
            }
        }
    }

    /// <summary>What the business keeps if it changes plan now, so it never pays twice for the same days.</summary>
    public async Task<PlanChangeCredit> GetPlanChangeCreditAsync(int businessId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var business = await db.Businesses
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == businessId, cancellationToken)
            .ConfigureAwait(false);
        return business == null
            ? PlanChangeCredit.None
            : await ResolvePlanChangeCreditAsync(db, business, _utcNow(), cancellationToken).ConfigureAwait(false);
    }

    private async Task<PlanChangeCredit> ResolvePlanChangeCreditAsync(
        GastroDbContext db,
        Business business,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        if (business.SubscriptionStatus == SubscriptionStatus.Trial)
        {
            return new PlanChangeCredit(0m, business.TrialEndsAtUtc);
        }

        // Only agreements that were authorized at some point have a period. The one in force wins over older ones.
        var current = await db.BusinessSubscriptions
            .AsNoTracking()
            .Where(s => s.BusinessId == business.Id && s.CurrentPeriodEndsAtUtc != null)
            .OrderByDescending(s => s.State == BillingSubscriptionState.Authorized)
            .ThenByDescending(s => s.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (current == null ||
            string.IsNullOrWhiteSpace(current.ProviderPreapprovalId) ||
            current.State is not (BillingSubscriptionState.Authorized or BillingSubscriptionState.Paused or BillingSubscriptionState.Cancelled))
        {
            return PlanChangeCredit.None;
        }

        if (current.FirstDebitAtUtc is { } firstDebitUtc && firstDebitUtc > utcNow)
        {
            // Nothing charged yet: a trial keeps its end date, and carried-over money keeps its unused share.
            return current.CreditArs > 0m
                ? PlanChangeCredit.FromUnusedTime(current.CreditArs, current.CreatedAtUtc, firstDebitUtc, utcNow)
                : new PlanChangeCredit(0m, firstDebitUtc);
        }

        MercadoPagoPreapprovalSnapshot? snapshot;
        try
        {
            snapshot = await _mercadoPagoClient.GetPreapprovalAsync(current.ProviderPreapprovalId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not read the last charge of business {BusinessId}.", business.Id);
            throw new InvalidOperationException("No pudimos consultar en Mercado Pago lo que ya pagaste. Intentá nuevamente.");
        }

        return snapshot is { LastChargedAmount: { } amount, LastChargedAtUtc: { } chargedAtUtc }
            ? PlanChangeCredit.FromUnusedTime(
                amount,
                chargedAtUtc,
                BillingPlanCatalog.ComputePeriodEndUtc(chargedAtUtc, current.BillingCycle),
                utcNow)
            : PlanChangeCredit.None;
    }

    private static void ApplyCancelledStatusToBusiness(Business business, DateTime utcNow)
    {
        if (business.SubscriptionStatus == SubscriptionStatus.Trial &&
            business.TrialEndsAtUtc.HasValue &&
            business.TrialEndsAtUtc.Value > utcNow)
        {
            return;
        }

        if (business.SubscriptionStatus == SubscriptionStatus.Active &&
            business.CurrentPeriodEndsAtUtc.HasValue &&
            business.CurrentPeriodEndsAtUtc.Value > utcNow)
        {
            return;
        }

        business.SubscriptionStatus = SubscriptionStatus.Suspended;
    }

    private static Task<bool> HasOtherAuthorizedSubscriptionAsync(
        GastroDbContext db,
        BusinessSubscription current,
        CancellationToken cancellationToken)
        => db.BusinessSubscriptions
            .AsNoTracking()
            .AnyAsync(
                s => s.BusinessId == current.BusinessId &&
                     s.Id != current.Id &&
                     s.State == BillingSubscriptionState.Authorized,
                cancellationToken);

    private static async Task<BusinessSubscription?> FindSubscriptionForSnapshotAsync(
        GastroDbContext db,
        MercadoPagoPreapprovalSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var byPreapproval = await db.BusinessSubscriptions
            .FirstOrDefaultAsync(s => s.ProviderPreapprovalId == snapshot.Id, cancellationToken)
            .ConfigureAwait(false);

        if (byPreapproval != null)
        {
            return byPreapproval;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.ExternalReference))
        {
            var extRef = snapshot.ExternalReference.Trim();
            return await db.BusinessSubscriptions
                .FirstOrDefaultAsync(s => s.ExternalReference == extRef, cancellationToken)
                .ConfigureAwait(false);
        }

        return null;
    }

    private static string BuildDeduplicationKey(MercadoPagoWebhookRequest request, string eventType, string resourceId)
    {
        if (!string.IsNullOrWhiteSpace(request.NotificationId))
        {
            return Truncate($"mp:evt:{request.NotificationId.Trim()}", 192);
        }

        if (!string.IsNullOrWhiteSpace(request.XRequestId))
        {
            return Truncate($"mp:req:{request.XRequestId.Trim()}", 192);
        }

        return Truncate($"mp:res:{eventType}:{resourceId.ToLowerInvariant()}", 192);
    }

    private static string ValidateEmail(string payerEmail)
    {
        var trimmed = (payerEmail ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed) ||
            !MailAddress.TryCreate(trimmed, out var parsed) ||
            !string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Ingresá un email válido para iniciar el cobro.");
        }

        return trimmed;
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];
}
