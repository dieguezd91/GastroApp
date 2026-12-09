# Public Demo Mode (`demo.mandilapp.com` / `/demo`)

Public demo mode lets visitors coming from `https://mandilapp.com` try the complete live Blazor Server application without registration, cards, or risk to real customer tenants.

## Architecture

- **Feature-flagged (`Demo:Enabled = false` by default):** All demo entry points and reset endpoints remain inactive unless explicitly enabled in environment configuration.
- **Dedicated isolated tenant:** Demo data lives in its own `Business` row (`Demo:BusinessSlug`, default `"demo"`) with `PlanTier.Local` and `SubscriptionStatus.Active`. `DemoOptions.IsSlugSafe` rejects `"principal"` so a misconfiguration can never overwrite or reset the default production tenant.
- **Zero primary-key collisions:** `DemoTenantService` seeds `DemoSeedBuilder` through `TenantWorkspaceRegistry.AllocateGlobalId`, keeping demo primary keys globally unique across all tenants in PostgreSQL, then atomically swaps the demo tenant via `PostgresWorkspaceBridge.ReplaceTenantWorkspace`.
- **Two demo roles & fast PIN switching:** `demo-admin` (`UserRole.Owner`, PIN `1234`) and `demo-cajero` (`UserRole.Employee`, PIN `5678`) are created with random internal secrets and preserved (`Id` and `PasswordHash`) across resets so active demo browser sessions survive a reset.
- **Automatic & manual reset:**
  - `DemoResetHostedService` seeds the demo tenant on startup (if empty) and restores it periodically (`Demo:ResetIntervalMinutes`, default `120`).
  - Visitors can restore the sample business on demand via `POST /api/demo/reset` (CSRF header + valid demo cookie + server-side cooldown `Demo:ManualResetCooldownSeconds`, default `15s`).
- **Production safety guards (when `DemoModeService.IsDemoBusiness(...)` is true):**
  - **Billing:** `BillingService` and `BillingSubscriptionService` block Mercado Pago checkout, subscription cancellation, and return reconciliation; `Pages/BillingSettings.razor` hides payment buttons and links to account creation.
  - **ARCA electronic invoicing:** `FiscalDocumentService` issues locally simulated CAEs and ARCA QR URLs (`UseSimulatedHomologation`-style) without ever contacting AFIP/ARCA endpoints.
  - **Team accounts:** `TeamService` protects `demo-admin` and `demo-cajero` from role changes, deactivation, password resets, PIN changes, or mass session revocation.
  - **Destructive wipe:** `DataResetService.ResetAll` is blocked for the demo tenant; `Pages/DataReset.razor` offers `"Restaurar datos de ejemplo"` instead.
  - **Slug reservation:** `TenantRegistrationService` rejects registering the demo slug (`"demo"`) while demo mode is enabled.

## Render Activation

Set the following environment variables on the Render Web Service (**Render → Service → Environment**):

| Variable | Value | Notes |
|---|---|---|
| `Demo__Enabled` | `true` | Enables `/demo`, `/api/auth/demo`, `/api/demo/reset`, and host routing |
| `Demo__Host` | `demo.mandilapp.com` | Hostname where `/` automatically redirects unauthenticated visitors to `/demo` |
| `Demo__ProductionAppUrl` | `https://gastroapp-a0no.onrender.com` | Target base URL for `"Crear mi negocio gratis"` links (`{ProductionAppUrl}/register`) so signups land on the main app host |
| `Demo__BusinessSlug` | `demo` | Optional (default `"demo"`; `"principal"` is rejected) |
| `Demo__ResetIntervalMinutes` | `120` | Optional periodic auto-reset interval (`0` disables scheduled resets) |
| `Demo__ManualResetCooldownSeconds` | `15` | Optional cooldown between manual `"Restaurar demo"` clicks |

Ensure `DATABASE_URL` (PostgreSQL) is configured on the service, because `/api/auth/demo` and `/api/demo/reset` require PostgreSQL persistence.

## Render Custom Domain & Cloudflare DNS (`demo.mandilapp.com`)

1. In **Render → Service → Settings → Custom Domains**, add `demo.mandilapp.com`. Render will show its target hostname (for example `gastroapp-a0no.onrender.com`).
2. In **Cloudflare → `mandilapp.com` → DNS → Records**, add a `CNAME` record:
   - **Type:** `CNAME`
   - **Name:** `demo`
   - **Target:** `gastroapp-a0no.onrender.com` (the exact hostname shown by Render)
   - **Proxy status:** Keep **DNS only** while Render issues the TLS certificate, then optionally switch to **Proxied** once verified (with Cloudflare SSL/TLS mode **Full (strict)**).
3. Wait for Render to show `demo.mandilapp.com` as **Verified** and **Certificate Issued**.

## Verification Checklist

- [ ] Visiting `https://mandilapp.com` and clicking **Ver demo** opens `https://demo.mandilapp.com` and lands directly inside **Mandil Bistró (Demo)** as Dueño without a login form.
- [ ] Dashboard shows loaded KPIs, open cash register, low-stock/out-of-stock alerts, cost-spike alert, and low-margin alert.
- [ ] POS (`/sales`) allows adding a product with variants (`Café Latte` / `Hamburguesa Bistró`), applying a discount, and paying with mixed methods.
- [ ] Clicking **Ver como Cajero** in the demo bar switches to `demo-cajero` on `/sales`; **Cambiar operador** supports PINs `1234` (Dueño) and `5678` (Cajero).
- [ ] `/settings/fiscal` shows **Simulación demo (ARCA)** and retrying the pending invoice generates a simulated CAE without calling AFIP/ARCA.
- [ ] `/settings/billing` blocks Mercado Pago checkout and offers **Crear mi negocio gratis (30 días)** pointing to `https://gastroapp-a0no.onrender.com/register`.
- [ ] Clicking **Restaurar demo** restores the preloaded catalog, sales, and registers without touching any real tenant in PostgreSQL.

## Turning Demo Mode Off

Set `Demo__Enabled=false` (or remove the variable) and restart the Render service. `/api/auth/demo` and `/api/demo/reset` immediately return `404`, and `/demo` displays an unavailable message.
