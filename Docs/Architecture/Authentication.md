# Authentication, Persistent Sessions & Operational Roles

GastroApp authenticates users per business tenant (`BusinessId`) using BCrypt credentials, revocable server-side sessions backed by an `HttpOnly` cookie (`gastroapp.sid`), and fine-grained operation permissions (`Permission`).

## Quick path

1. Browser login submits `(businessSlug, username, password)` via `wwwroot/js/auth-session.js` to `POST /api/auth/session` with header `X-GastroApp-Request: 1`.
2. `AuthEndpoints` validates credentials via `IAuthSessionStore` (`PostgresAuthSessionStore` when PostgreSQL is configured, `InMemoryAuthSessionStore` in JSON mode), sets `gastroapp.sid` (`HttpOnly`, `SameSite=Lax`, `Secure=Request.IsHttps`), and returns `{ sessionId, username }`.
3. `Login.razor` calls `AuthService.AdoptSession(sessionId, username)` and navigates client-side to `/` without forcing a page reload.
4. Self-service business registration (`Pages/Register.razor` -> `POST /api/auth/register`) atomically creates a new `Business` (`PlanTier` chosen at signup — `Recetas` by default or `Local`, never a tier unavailable for checkout — with a 30-day `SubscriptionStatus.Trial`), its main `Branch`, its `Owner` user, and the `workspace_init` marker via `TenantRegistrationService`, then immediately issues and adopts a `gastroapp.sid` session.
5. On full reload, screen lock, or Blazor circuit replacement, `AuthService` hydrates `AuthSessionContext` (`User`, `Business`, `BranchId`) from `gastroapp.sid` via `IHttpContextAccessor`. When backed by `PostgresAuthSessionStore`, `AuthService` caches the resolved context per circuit for 3 seconds (`RemoteContextCacheDuration`, cleared immediately on `Login`, `AdoptSession`, `Logout`, and `RefreshContext()`) to avoid N+1 database round-trips within a single Blazor render pass while keeping remote revocations bounded.

## Session Storage & Revocation (`P4`)

| Aspect | Implementation | Notes |
|---|---|---|
| Token security | 32-byte CSPRNG opaque token in `gastroapp.sid`; only SHA-256 hex (`TokenHash`) is persisted in `UserSessions` | Raw tokens are never stored in the database |
| CSRF protection | `POST /api/auth/session`, `POST /api/auth/demo`, `POST /api/demo/reset`, `POST /api/auth/register`, `POST /api/auth/pin-switch`, and `POST /api/auth/logout` require `X-GastroApp-Request: 1` | Rejects cross-origin form submissions with `400 Bad Request` |
| Public demo entry & reset | `POST /api/auth/demo` (`AuthEndpoints.HandleDemoLoginAsync`) and `POST /api/demo/reset` (`AuthEndpoints.HandleDemoResetAsync`) via `Pages/DemoEntry.razor` & `MainLayout` | Feature-flagged (`Demo:Enabled`); issues normal revocable `UserSession` cookies for the isolated `demo` tenant (`demo-admin` / `demo-cajero`) and enforces demo-session + cooldown checks on reset. See [DemoMode.md](DemoMode.md) |
| Fast operator PIN switch (`M18`) | `POST /api/auth/pin-switch` (`AuthEndpoints.HandlePinSwitchAsync`), `IAuthSessionStore.SwitchOperatorByPinAsync`, `TenantUserService.GetPinOperatorsAsync`/`AuthenticateByPinAsync`, `AuthService.SwitchOperatorByPin` (local fallback), `Shared/OperatorPinSwitchDialog.razor` (`MainLayout` topbar) | Requires an active session cookie (`gastroapp.sid`), strictly restricts target `UserId` to the cookie's `BusinessId` and active PIN-enabled users, atomically revokes the previous session, rotates the `HttpOnly` cookie, and calls `AuthService.AdoptSession` |
| Supervisor PIN discount authorization (`M05`) | Scoped `SupervisorAuthorizationService`, `TenantUserService.VerifySupervisorPinAsync`, `SaleService.RequiresSupervisorDiscountAuthorization`, `Shared/Pos/SupervisorPinDialog.razor` | Enforces `Permission.AuthorizeSupervisorAction` within the active tenant when cashier discounts exceed `MaxCashierDiscountPercent` (`RequireSupervisorPinForDiscounts = true`) and records `Sale.DiscountAuthorizedByUserId`/`DiscountAuthorizedByUsername` |
| Stale / revoked identity | Missing, expired, deactivated (`!IsActive`), password-changed (`PasswordHash != PasswordHashSnapshot`), or revoked (`RevokedAtUtc != null`) sessions fail closed | Lazy invalidation revokes the stored session and clears circuit identity (≤3s TTL for remote revocations in PostgreSQL mode) |
| Timing-oracle guard | `TenantUserService.AuthenticateAsync` runs a constant-work dummy `BCrypt.Verify` on missing business/user paths | Prevents cross-tenant username enumeration via response latency |
| Remote revocation | `TenantUserService.SetUserActiveAsync`, `ResetPasswordAsync`, `RevokeSessionAsync`, and `RevokeUserSessionsAsync` | Deactivating an employee or resetting their password atomically revokes all active sessions and refreshes cached tenant users |
| Team management UI (`M18`) | `/settings/team` (`Pages/TeamSettings.razor` + Scoped `TeamService`) | Create accounts, assign roles (`Owner`/`Admin` hierarchy enforced), reset passwords, set/clear 4–6 digit PIN (`SetPinAsync`), deactivate/reactivate, and revoke active sessions (degrades safely in JSON fallback mode) |
| Explicit logout | `AuthService.Logout()` revokes the session, sets `_loggedOutInCircuit`, and `POST /api/auth/logout` deletes `gastroapp.sid` and clears `localStorage` slug state | Prevents re-hydrating from a stale request cookie or leaking tenant slugs on shared terminals |

## Multi-Tenant Scoping (`P2`), Commercial Plans (Capa 1) & Operational Roles (`P3`)

Users carry `BusinessId` (`ITenantScoped`) and optional `DefaultBranchId`, with unique `(BusinessId, NormalizedUsername)` so distinct businesses can share usernames such as `admin` or `caja1`. On `/login`:

- Providing the business slug or display name matches via `BusinessRules.SuggestSlug` (e.g., `"Café del Barrio"` resolves `"cafe-del-barrio"`).
- Leaving the business field blank auto-resolves when the active username is unique across active businesses, and falls back to `principal` when ambiguous.
- `NavMenu` displays the active business's slug next to the user role so operators always see their tenant identifier.

### Commercial Plan Tiers & Feature Gating

`Business` persists `PlanTier`, `SubscriptionStatus`, `TrialEndsAtUtc`, and `CurrentPeriodEndsAtUtc` (migration `20261130174341_AddBusinessPlanAndTrial`; existing default business `principal` keeps active `Salon` access). `PlanAccessService` is the single owner of plan/trial rules:

| Plan Tier | Enabled Modules / Routes | Default for New Signups |
|---|---|---|
| `PlanTier.Recetas` (`1`) — *Recetas y Costos* | `/recipes`, `/ingredients`, `/ingredients/*/movements`, `/stock/count`, `/products`, `/product-categories`, `/suppliers`, `/invoices`, dedicated Tier 1 `/` home | Yes (30-day `SubscriptionStatus.Trial`) |
| `PlanTier.Local` (`2`) — *Local en Marcha* | Adds `/sales`, `/cash`, `/cash/history`, `/sales/history`, `/summary`, `CashStatusBadge`, and full POS/Cash `/` dashboard | Upgrade target (Capa 2) |
| `PlanTier.Salon` (`3`) — *Salón y Producción* | Reserves future modules (tables, waiter PIN app, KDS, batches) | Active on default `principal` tenant |

- **UI gating:** `MainLayout.razor` (`!PlanAccess.CanAccessPath(relativePath)`), `NavMenu.razor`, and `Pages/Index.razor` hide unavailable modules, show remaining trial days, and render upgrade/expired cards without deleting tenant data. `/settings/billing` is explicitly exempted in `PlanAccessService.CanAccessPath` so `Owner`/`Admin` accounts with `Permission.ManageBilling` can manage or reactivate subscriptions even when a trial or plan is inactive, while `/settings/fiscal` and `/settings/reset` remain blocked.
- **Service-level gating:** All 13 scoped domain services call `ITenantStorageAccessor.RequireModuleAccess(...)` at write and gated read boundaries, throwing `PlanAccessDeniedException` (a subclass of `UnauthorizedAccessException`) when a module is outside the active tier or when a trial/subscription is expired or suspended.
- **Billing & Subscriptions (Capa 2):** Implemented in `BillingSubscriptionService`, `BillingService`, `BillingEndpoints` (`POST /api/billing/webhooks/mercadopago`), and `Pages/BillingSettings.razor`, gated behind `Billing:MercadoPago:Enabled` (`false` by default). See [Billing.md](Billing.md).

| Role | Spanish Label | Granted Permissions |
|---|---|---|
| `Owner` (`2`), `Admin` (`0`) | Dueño / Administrador | All permissions (including `ManageFiscalSettings`, `ResetBusinessData`, `ManageBilling`, and managing other `Owner`/`Admin` accounts) |
| `Manager` (`3`) | Encargado | Operational, cash, history, cancellations/refunds, catalog, stock, recipes, purchasing, reports, and `ManageTeam` for non-owner roles |
| `Cashier` (`4`) | Cajero | `ViewOperationalDashboard`, `SellPos`, `TakeTableOrders`, `ManageCash` (excluded from history, catalog, stock, fiscal settings, and data reset) |
| `Employee` (`1`) | Empleado | `ViewOperationalDashboard`, `SellPos` |
| `Waiter` (`5`) | Mozo | `ViewOperationalDashboard`, `TakeTableOrders` |
| `Kitchen` (`6`) | Cocina | `ViewOperationalDashboard`, `OperateKitchen` |

`NavMenu`, `MainLayout`, page `OnInitialized`/`OnParametersSet` guards, action callbacks, `DataStorageService.RequireLivePermission`, and `SaleService` / `CashRegisterService` / `SaleHistoryService` / `IngredientService` / `StockCountService` / `ProductService` / `InvoiceService` all enforce `Permission` directly.

## Verification

Run the automated xUnit suite and legacy authentication/regression harnesses:

```powershell
dotnet build GastroApp.sln
dotnet test GastroApp.sln --no-build
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-auth-isolation.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-publish-assets.ps1
```
