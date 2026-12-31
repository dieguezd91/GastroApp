# Mercado Pago Activation Guide

How to turn on the Mercado Pago subscription billing described in [Billing.md](Billing.md). Billing is shipped disabled (`Billing:MercadoPago:Enabled = false` in `appsettings.json`). Do not change that file to turn it on. Configure the deployment with environment variables instead, and never commit secrets.

## 1. Settings

ASP.NET Core maps `__` in environment variable names to `:` in configuration keys.

| Environment variable (Render → service → *Environment*) | Value |
| --- | --- |
| `Billing__MercadoPago__Enabled` | `true` |
| `Billing__MercadoPago__AccessToken` | The application's *Access Token* (`APP_USR-...`). Use the sandbox seller's token while testing (step 3). |
| `Billing__MercadoPago__WebhookSecret` | The *clave secreta* that Mercado Pago generates for the webhook (step 2). |
| `Billing__MercadoPago__AppBaseUrl` | The public HTTPS origin of the app, with no trailing slash, for example `https://<your-service>.onrender.com` or the custom domain. |

Optional: `Billing__MercadoPago__SupportContactUrl` (defaults to `https://mandilapp.com/#planes`) and `Billing__MercadoPago__WebhookTimestampToleranceSeconds` (defaults to `300`).

Checkout needs `Enabled`, `AccessToken` and `AppBaseUrl`. The webhook needs `Enabled`, `AccessToken` and `WebhookSecret`; without them it answers `503`. PostgreSQL (`DATABASE_URL`) must be configured, because billing does not run on `data.json`.

## 2. Mercado Pago developer panel

1. Open *Tus integraciones* and create an application (or open the existing one). Choose the subscriptions product.
2. Copy the *Access Token* from *Credenciales*.
3. Under *Webhooks → Configurar notificaciones*:
   - URL: `{AppBaseUrl}/api/billing/webhooks/mercadopago`. Fill in the test-mode URL and the production URL separately.
   - Events: the subscription events, which are *Planes y suscripciones* (`subscription_preapproval`) and authorized payments (`subscription_authorized_payment`).
   - Save, then copy the generated *clave secreta* into `Billing__MercadoPago__WebhookSecret`. If you regenerate it, update the variable as well.
4. Redeploy, or restart the Render service, so it picks up the variables.

## 3. Sandbox test before charging real cards

Mercado Pago subscriptions can be tested only between test accounts:

1. Under *Cuentas de prueba*, create one **seller** and one **buyer** test user for Argentina (MLA).
2. Log in as the test seller and use **that account's** Access Token in `Billing__MercadoPago__AccessToken`.
3. In the app, the email entered in the checkout modal must be the **test buyer's** email. Complete the Mercado Pago checkout while logged in as that buyer, using a test card.

Checklist:

- [ ] Registering a new business on `/register` with *Local en Marcha* lands on `/settings/billing?welcome=1` and shows the welcome card.
- [ ] **Más tarde** goes to `/`, and the business keeps a 30-day `Local` trial.
- [ ] **Configurar débito automático** → **Ir a Mercado Pago** opens the Mercado Pago checkout for the right amount and cycle.
- [ ] **Unverified assumption, check it here:** for a business in trial, Mercado Pago charges **nothing** at authorization (apart from any card-validation hold it refunds), and the subscription's next payment date is the trial end. If it charges right away, `auto_recurring.start_date` is not honored in the pending / `init_point` flow. Disable billing again and switch to the fallback, which is a `preapproval_plan` with `free_trial`.
- [ ] After authorization, the webhook arrives (Render logs show `POST /api/billing/webhooks/mercadopago` with `200`), and `/settings/billing` shows *Débito automático: Autorizada* with `… · Próximo débito dd/MM/yyyy` (the trial end).
- [ ] A webhook with a bad signature gets `401`. You can test this with the panel's *Simular notificación* after changing the secret locally.
- [ ] Cancelling from `/settings/billing` cancels the preapproval in Mercado Pago.
- [ ] Changing from *Local en Marcha* to *Salón y Producción* activates the new plan and leaves only the new preapproval active in Mercado Pago.
- [ ] After a real charge, that change offers the unused amount as credit, charges nothing at authorization, and schedules the first debit for the date shown in the form.

## 4. Going live

1. Replace the sandbox seller token with the production *Access Token* of the real collecting account.
2. Point the production webhook URL to the production `AppBaseUrl` and update `WebhookSecret` if the panel shows a different one.
3. Run one real low-risk check: a subscription you cancel right after it is authorized.

## 5. Turning it off

Set `Billing__MercadoPago__Enabled=false`, or delete the variable, and restart. Checkout and the welcome offer disappear and the webhook answers `503`. Existing subscriptions stay in the database and in Mercado Pago. Cancel them in Mercado Pago if they must stop charging.
