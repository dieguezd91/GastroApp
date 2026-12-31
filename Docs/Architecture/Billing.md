# Commercial Billing & Mercado Pago Subscriptions

GastroApp supports recurring commercial subscriptions via Mercado Pago Preapproval (`POST /preapproval`), with live checkout gated behind a feature flag (`Billing:MercadoPago:Enabled = false` by default).

## Commercial Plan Catalog (`BillingPlanCatalog`)

| Plan Tier | Display Name | Monthly (ARS) | Annual Total (ARS) | Checkout Status |
|---|---|---|---|---|
| `PlanTier.Recetas` (`1`) | Recetas y Costos | \$6.900 | \$66.000 (\$5.500/mes) | Available (`IsAvailableForCheckout = true`) |
| `PlanTier.Local` (`2`) | Local en Marcha | \$19.900 | \$190.800 (\$15.900/mes) | Available (`IsAvailableForCheckout = true`) |
| `PlanTier.Salon` (`3`) | Salón y Producción | \$34.900 | \$334.800 (\$27.900/mes) | Available (`IsAvailableForCheckout = true`) |

## Persistence Schema (Migration `20261201154220_AddBillingSubscriptionsAndWebhookEvents`)

- **`BusinessSubscriptions`** (`ITenantScoped`):
  - Tracks per-business recurring subscription attempts and active agreements (`PlanTier`, `BillingCycle`, `AmountArs`, `Currency`, `ExternalReference`, `ProviderPreapprovalId`, `ProviderPayerEmail`, `CheckoutUrl`, `State`, `ProviderRawStatus`, `NextPaymentDateUtc`, `CurrentPeriodEndsAtUtc`, `ProviderLastModifiedUtc`, `CreatedByUserId`, `CreatedAtUtc`, `UpdatedAtUtc`, `CancelledAtUtc`).
  - Unique index on `ExternalReference`, filtered unique index on non-null `ProviderPreapprovalId`, and `DeleteBehavior.Restrict` on `Business`.
- **`BillingWebhookEvents`**:
  - Idempotency and audit table keyed by unique `DeduplicationKey` (`mp:evt:{NotificationId}`, fallback `mp:req:{XRequestId}`, fallback `mp:res:{EventType}:{ResourceId}`).
  - Tracks `BillingWebhookProcessingStatus` (`Received`, `Processed`, `Ignored`, `Failed`), allowing Mercado Pago retries to re-process `Failed` events while short-circuiting `Processed` and `Ignored` duplicates.

## Configuration & Feature Flag

Non-secret defaults live in `appsettings.json` under `Billing:MercadoPago`:

```json
"Billing": {
  "MercadoPago": {
    "Enabled": false,
    "BaseUrl": "https://api.mercadopago.com",
    "AppBaseUrl": "",
    "WebhookTimestampToleranceSeconds": 300,
    "SupportContactUrl": "https://mandilapp.com/#planes"
  }
}
```

For environments with live or sandbox checkout enabled, supply secrets via `dotnet user-secrets` or environment variables (never in `appsettings.json`):

- `Billing__MercadoPago__Enabled=true`
- `Billing__MercadoPago__AccessToken=<mercado-pago-access-token>`
- `Billing__MercadoPago__WebhookSecret=<mercado-pago-webhook-secret>`
- `Billing__MercadoPago__AppBaseUrl=https://<host>`

When `Enabled` is `false` (default) or credentials are missing, `BillingSubscriptionService.StartCheckoutAsync` rejects checkout requests, `/settings/billing` displays a read-only notice banner, and `POST /api/billing/webhooks/mercadopago` fails closed with `503 Service Unavailable`.

## Plan Choice at Signup

`/register` lets the user pick the package (`Recetas`, `Local` or `Salon`) and, when checkout is configured, the billing cycle. `POST /api/auth/register` accepts an optional numeric `planTier`; `TenantRegistrationService.RegisterBusinessAsync` starts the 30-day trial on that tier, defaults to `Recetas` when it is omitted, and rejects tiers that are undefined or not `IsAvailableForCheckout` before creating any row. Links can preselect the package with `/register?plan=local&cycle=annual` (`plan` matches `BillingPlanDefinition.Code`).

Payment stays optional: no card is asked at signup. When `IsConfiguredForCheckout` is true, a successful signup lands on `/settings/billing?welcome=1&cycle=monthly|annual`, which shows a welcome card (trial plan, days left, first-debit date) with **Configurar débito automático** (opens the existing checkout modal with the chosen cycle) and **Más tarde** (goes to `/`). When checkout is not configured, signup goes to `/` as before.

## Checkout & Webhook Lifecycle

1. **Checkout initiation (`/settings/billing` -> `BillingService.StartCheckoutAsync` -> `BillingSubscriptionService.StartCheckoutAsync`):**
   - Requires `Permission.ManageBilling` (`Owner` / `Admin` only) and PostgreSQL persistence.
   - Creates a `Pending` `BusinessSubscription` with unique `ExternalReference` and calls `POST /preapproval` with `X-Idempotency-Key` and `BackUrl = {AppBaseUrl}/settings/billing?checkout=return&ref={ExternalReference}`.
   - **Trial deferral:** when the business is in `SubscriptionStatus.Trial` and `TrialEndsAtUtc` is more than one hour away, the request carries `auto_recurring.start_date = TrialEndsAtUtc` (UTC ISO 8601 with milliseconds, `Z` suffix) so the trial is kept and the first debit is scheduled for its end. Otherwise `start_date` is omitted and Mercado Pago charges when the payer authorizes. The subscription's `NextPaymentDateUtc` falls back to that date when the provider response has none. That `start_date` defers the first debit in the pending / `init_point` flow is not yet verified against the live API: check it in sandbox before enabling (see [MercadoPagoActivation.md](MercadoPagoActivation.md)).
   - **Credit on plan change (`PlanChangeCredit`):** what the business already paid and has not used is converted into time on the new plan, and `start_date` moves the first debit to the end of that time. The paid amount and date come from `summarized.last_charged_amount` / `last_charged_date` of the current agreement. Example: with $9.950 unused, Salón (`$34.900`/month) starts charging about 9 days later. `CreditArs` and `FirstDebitAtUtc` are stored on the new subscription, so a second change before its first debit keeps the remaining credit. A business that authorized during its trial and has not been charged keeps the trial end date. If Mercado Pago cannot be read, the checkout stops instead of ignoring the credit. Mercado Pago accepts a `start_date` at most two years ahead, so a change whose credit lasts longer is rejected with a message to contact support.
   - If the provider call fails, the pending row is marked `Cancelled` (`checkout_error`).
2. **Return reconciliation (`/settings/billing?checkout=return&ref=...`):**
   - `BillingSettings.razor` loads asynchronously (`OnInitializedAsync`, zero sync-over-async calls) and reconciles the tenant-scoped subscription against `GET /preapproval/{id}`.
3. **Signed webhooks (`POST /api/billing/webhooks/mercadopago`):**
   - `MercadoPagoWebhookSignatureVerifier` validates `x-signature` (`ts`, `v1`) and `x-request-id` against the manifest `id:{lowercase(data.id)};request-id:{x-request-id};ts:{ts};` using `HMACSHA256` and `CryptographicOperations.FixedTimeEquals`, enforcing `WebhookTimestampToleranceSeconds`. Mercado Pago sends `ts` in milliseconds; values `>= 1e11` are treated as milliseconds for the replay window only (seconds are still accepted), while the signed manifest always uses the raw `ts`. Invalid signatures return `401 Unauthorized`.
   - Supported topics (`subscription_preapproval`, `subscription_authorized_payment`) fetch authoritative state from Mercado Pago (`GET /preapproval/{id}` / `GET /authorized_payments/{id}`), reject mismatched `Currency` or `TransactionAmount`, guard against out-of-order `LastModifiedUtc` updates, and apply state transitions transactionally:
     - `authorized`: sets subscription `Authorized`, marks prior `Authorized`/`Paused`/`PaymentFailed` subscriptions for the business as `Superseded`, updates `Business.PlanTier`, sets `Business.SubscriptionStatus = Active`, clears `TrialEndsAtUtc`, and sets `CurrentPeriodEndsAtUtc`. After the commit, every `Superseded` agreement without `CancelledAtUtc` is cancelled in Mercado Pago so the business is not charged for both plans; the webhook event becomes `Processed` only after that call succeeds, so a failure or interruption is retried on redelivery. A late `authorized` notification for a `Superseded` agreement never restores the old plan.
     - `paused` or rejected `authorized_payment`: sets subscription `Paused` / `PaymentFailed` and updates `Business.SubscriptionStatus = PastDue` (unless another authorized subscription exists).
     - `cancelled`: marks subscription `Cancelled`; preserves an unexpired `Trial` (for cancelled pending checkouts) or remaining paid `CurrentPeriodEndsAtUtc` period before transitioning `Business.SubscriptionStatus` to `Suspended`.
4. **Access & Route Exemption:**
   - `PlanAccessService.CanAccessPath` explicitly exempts `/settings/billing` so `Owner`/`Admin` accounts can manage or reactivate plans even when `SubscriptionStatus` is expired `Trial`, `PastDue`, or `Suspended`. `/settings/fiscal` and `/settings/reset` remain blocked when `!IsCurrentPlanActive`.
   - `BillingService` calls `AuthService.RefreshContext(notify: true)` after mutations so `NavMenu` and `MainLayout` reflect updated plan access immediately.

## Verification

```powershell
dotnet build GastroApp.sln
dotnet test GastroApp.sln --no-build
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-auth-isolation.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-publish-assets.ps1
```
