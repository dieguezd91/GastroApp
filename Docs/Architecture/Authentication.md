# Authentication, Persistent Sessions & Operational Roles

GastroApp authenticates users per business tenant (`BusinessId`) using BCrypt credentials, revocable server-side sessions backed by an `HttpOnly` cookie (`gastroapp.sid`), and fine-grained operation permissions (`Permission`).

## Quick path

1. Browser login submits `(businessSlug, username, password)` via `wwwroot/js/auth-session.js` to `POST /api/auth/session` with header `X-GastroApp-Request: 1`.
2. `AuthEndpoints` validates credentials via `IAuthSessionStore` (`PostgresAuthSessionStore` when PostgreSQL is configured, `InMemoryAuthSessionStore` in JSON mode), sets `gastroapp.sid` (`HttpOnly`, `SameSite=Lax`, `Secure=Request.IsHttps`), and returns `{ sessionId, username }`.
3. `Login.razor` calls `AuthService.AdoptSession(sessionId, username)` and navigates client-side to `/` without forcing a page reload.
4. On full reload, screen lock, or Blazor circuit replacement, `AuthService.CurrentUser` automatically hydrates from the `gastroapp.sid` cookie via `IHttpContextAccessor` and revalidates the stored session and live user on every check.

## Session Storage & Revocation (`P4`)

| Aspect | Implementation | Notes |
|---|---|---|
| Token security | 32-byte CSPRNG opaque token in `gastroapp.sid`; only SHA-256 hex (`TokenHash`) is persisted in `UserSessions` | Raw tokens are never stored in the database |
| CSRF protection | `POST /api/auth/session` and `POST /api/auth/logout` require `X-GastroApp-Request: 1` | Rejects cross-origin form submissions with `400 Bad Request` |
| Stale / revoked identity | Missing, expired, deactivated (`!IsActive`), password-changed (`PasswordHash != PasswordHashSnapshot`), or revoked (`RevokedAtUtc != null`) sessions fail closed | Lazy invalidation revokes the stored session and clears circuit identity |
| Remote revocation | `TenantUserService.SetUserActiveAsync`, `RevokeSessionAsync`, and `RevokeUserSessionsAsync` | Deactivating an employee atomically revokes all active sessions |
| Explicit logout | `AuthService.Logout()` revokes the session, sets `_loggedOutInCircuit`, and `POST /api/auth/logout` deletes `gastroapp.sid` | Prevents re-hydrating from a stale request cookie in the same circuit |

## Multi-Tenant Scoping (`P2`) & Operational Roles (`P3`)

Users carry `BusinessId` (`ITenantScoped`) and optional `DefaultBranchId`, with unique `(BusinessId, NormalizedUsername)` so distinct businesses can share usernames such as `admin` or `caja1`. Leaving the business field blank on `/login` defaults to `principal`.

| Role | Spanish Label | Granted Permissions |
|---|---|---|
| `Owner` (`2`), `Admin` (`0`) | Dueño / Administrador | All permissions (including `ManageFiscalSettings`, `ResetBusinessData`, and managing other `Owner`/`Admin` accounts) |
| `Manager` (`3`) | Encargado | Operational, cash, history, cancellations/refunds, catalog, stock, recipes, purchasing, reports, and `ManageTeam` for non-owner roles |
| `Cashier` (`4`) | Cajero | `ViewOperationalDashboard`, `SellPos`, `ManageCash` (excluded from history, catalog, stock, fiscal settings, and data reset) |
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
