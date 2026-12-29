# PostgreSQL Persistence & Multi-Tenant Root

GastroApp is migrating incrementally from single-file JSON persistence (`data.json`) to PostgreSQL with Entity Framework Core (`Npgsql.EntityFrameworkCore.PostgreSQL`), introducing multi-business (`Business`) and multi-branch (`Branch`) tenant boundaries from the root up.

## Quick path

Configure PostgreSQL locally with .NET user-secrets (never commit secrets into `appsettings.json`):

```powershell
dotnet user-secrets set "ConnectionStrings:Default" "Host=localhost;Port=5432;Database=gastroapp;Username=postgres;Password=YOUR_PASSWORD"
dotnet run
```

When `ConnectionStrings:Default` or `DATABASE_URL` is configured, startup runs `DatabaseInitializer.InitializeIfConfiguredAsync`, applies pending EF Core migrations (`Data/Migrations/`), and ensures the default business (`principal`) and main branch (`principal` / `Casa central`) exist.

## Architecture & Invariants

| Concern | Implementation | Reason |
|---|---|---|
| DbContext lifetime | `IDbContextFactory<GastroDbContext>` registered via `AddGastroPersistence` | Blazor Server circuits are long-lived; short-lived contexts per operation avoid concurrency and stale-tracking defects |
| Connection resolution | `PostgresConnectionResolver` checks `ConnectionStrings:Default` then `DATABASE_URL` | Supports local `appsettings`/user-secrets and Render `postgres://` / `postgresql://` URIs without exposing credentials on parse failure |
| Tenant markers | `ITenantScoped` (`BusinessId`) and `IBranchScoped : ITenantScoped` (`BranchId`) | Explicit compile-time contracts for upcoming tenant-scoped domain tables |
| Business uniqueness & plans | `Businesses.Slug` normalized (`[a-z0-9-]+`, 2–64 chars), unique index; `PlanTier`, `SubscriptionStatus`, `TrialEndsAtUtc`, `CurrentPeriodEndsAtUtc` (`20261130174341_AddBusinessPlanAndTrial`); `OperationalSettingsJson` (`20261201174023_AddBusinessConfigProductOptionsAndSupervisorAuth`) | Stable tenant identity, commercial plan/trial state (`principal` backfilled to active `Salon`; new signups start on 30-day `Recetas` trial), and per-tenant operational configuration (`BusinessOperationalSettings`) |
| Branch invariants | Unique `(BusinessId, Code)`, filtered unique index `IX_Branches_BusinessId_SingleMain` (`"IsMain" = true`), `DeleteBehavior.Restrict` | Guarantees at most one main branch per business and prevents accidental cascade deletion |
| Catalog, recipes & purchasing (`P1`, `P10`, `P11`, `M02`, `M14`) | `ProductCategories`, `Products` (`RecipeId` FK `Restrict`), `ProductOptionGroups`, `ProductOptionItems`, `Recipes` (`WastePercent`, `HasUnknownCost`), `RecipeIngredients` (`WastePercent`), `RecipeSubRecipes` (`SubRecipeId` FK `Restrict`, `WastePercent`, unique `(RecipeId, SubRecipeId)`), `Ingredients`, `StockMovements`, `StockCounts`, `StockCountLines`, `Suppliers` (filtered unique `(BusinessId, Cuit)`), `Invoices` (`Status`, `ReplacesInvoiceId`), `InvoiceItems`, `InvoiceTaxes` | Full multi-tenant isolation, configurable product variants/add-ons (`20261201174023_AddBusinessConfigProductOptionsAndSupervisorAuth`), stable product–recipe linkage, preparation waste and nested subrecipes (`20261201165607_AddAdvancedRecipesWasteAndSubRecipes`), and ACID stock/cost reconciliation in `PostgresCatalogAndPurchasingStore` |
| Sales, cash, refunds & idempotency (`P1`, `P8`, `P9`, `P12`, `D1`, `M03`, `M05`, `M13`) | `CashRegisters` (`IX_CashRegisters_SingleOpenPerBranch`), `CashMovements`, `CashCounts`, `CashCountLines`, `DailySummaries`, `Sales` (`RecordedOffline`, `ClientRecordedAt`, `DiscountAuthorizedByUserId`, `DiscountAuthorizedByUsername`, `ReceiptPrintCount`, `LastReceiptPrintedAtUtc`, `LastReceiptPrintedByUsername`), `SaleItems` (`HasStockConsumptionSnapshot`, `SelectedOptionsSummary`), `SalePayments`, `SaleStockConsumptions`, `SaleRefunds`, `SaleRefundLines`, `SaleRefundPayments`, `FiscalDocuments` (`IX_FiscalDocuments_BusinessId_ClientOperationId`, `IX_FiscalDocuments_BusinessId_VoucherNumber`), `IdempotencyRecords` | ACID POS/cash/refund workflows in `PostgresSalesAndCashStore`, reprint copy tracking, deferred/authorized ARCA fiscal documents (`20261201184415_AddFiscalDocumentsAndReceiptTracking`), variant/supervisor metadata (`20261201174023_AddBusinessConfigProductOptionsAndSupervisorAuth`), and duplicate prevention |
| Server-saved POS carts (`P5`, `M03`) | `PosCartDrafts` (`IX_PosCartDrafts_ActivePerOperator`, `IX_PosCartDrafts_BusinessId_ClientOperationId`), `PosCartDraftLines` (`SelectedOptionsSummary`) | `IPosCartStore` (`PostgresPosCartStore` / `InMemoryPosCartStore`) persists active operator carts and suspended branch drafts with their selected variant summaries and `ClientOperationId` across Blazor reconnects |
| Atomic creation | `TenantService.CreateBusinessAsync` runs inside `BeginTransactionAsync` | Creating a business and its main branch succeeds or rolls back together |

## Runtime Cutover & Multi-Tenant Isolation

When `ConnectionStrings:Default` or `DATABASE_URL` is configured:

1. `AddGastroDomainServices` registers all domain services (`ProductService`, `RecipeService`, `IngredientService`, `InvoiceService`, `SaleService`, `SaleHistoryService`, `CashRegisterService`, `BusinessSettingsService`, `UserService`, `DataResetService`, etc.), `AuthService`, `PlanAccessService`, and `ITenantStorageAccessor` as **Scoped** per Blazor circuit.
2. `AddGastroPersistence` registers `TenantWorkspaceRegistry` (Singleton) with globally unique atomic ID counters initialized from PostgreSQL `MAX(Id)` across all tables (synchronized on direct `TenantUserService`/`TenantRegistrationService` writes) and memoized `(businessId, requestedBranchId)` branch resolution (cleared on `InvalidateTenant`), preventing both primary-key collisions and N+1 branch lookups.
3. `TenantStorageAccessor` resolves the authenticated circuit's `(CurrentBusinessId, CurrentBranchId)` to its dedicated isolated workspace in `TenantWorkspaceRegistry`, fails closed with a fresh read-only empty workspace when unauthenticated, and enforces active-plan and module gating (`RequireModuleAccess`) on domain service boundaries via `PlanAccessService`.
4. `PostgresWorkspaceBridge` hydrates on-demand tenant workspaces synchronously (`LoadTenantWorkspace` -> `EnsureWorkspaceInitMarker` + `Hydrate`) to avoid Blazor Server `RendererSynchronizationContext` deadlocks, synchronizes saves and resets under the strict `storage.SyncRoot -> _syncLock` lock hierarchy, scopes operational deletions to the active branch while preserving `PosCartDrafts`, `WorkspaceInitScope`, sibling-branch records, and referenced `Suppliers`, and refreshes cached `Users` (deep-cloned under `SyncRoot`) whenever `TenantUserService` modifies team members.
5. `DatabaseInitializer.InitializeIfConfiguredAsync` applies EF Core migrations (`Data/Migrations/`), ensures the default business (`principal`, active `Salon` plan) and owner exist, and registers the default workspace in `TenantWorkspaceRegistry`.
6. New businesses sign up atomically through `TenantRegistrationService` (`POST /api/auth/register` / `/register`) with a 30-day free trial on `PlanTier.Recetas`, a clean empty workspace, concurrent duplicate-slug handling, and UI + service-level module gating enforced by `PlanAccessService`.

Circuits of the same tenant share one in-memory workspace. Every service that changes it (sales, cash, stock, invoices, catalog, recipes, suppliers, settings, users and electronic documents) holds `storage.SyncRoot` for each whole write (validation, mutation, and save), so simultaneous terminals never overwrite each other's stock or cash. The lock only covers a single application instance.

Queries take the same lock through `storage.EnterScope()` and return a copy of the list, so a screen can walk it while another terminal adds or removes records. The records themselves are shared: change them only through a service. The scope is a `ref struct`, which the compiler does not allow across an `await`.

Calling ARCA never holds `SyncRoot`. `FiscalDocumentService` stores the pending document, releases the lock, waits for the answer, and takes the lock again to store the result. `FiscalEmissionGate` sends one document at a time per workspace, so two terminals invoicing the same sale produce a single voucher; queuing without sending does not wait for it. Lock order: `FiscalEmissionGate -> SyncRoot -> _syncLock`.

### How a save works

`SaveToFile` stores only the records that changed, in one transaction:

1. `WorkspaceBaseline` keeps a fingerprint of every record as the database holds it. `WorkspaceFingerprint` derives the compared columns from the EF model, so a newly mapped column is included automatically.
2. `WorkspaceChanges` compares memory with the baseline, and `WorkspaceChangeWriter` inserts, updates, or deletes just those rows. Column mapping lives in `WorkspaceSnapshotMapper`: a new column must be added there.
3. The baseline advances only after the commit. If a save fails, its changes stay pending in memory and the next save, or a retry with the same `ClientOperationId`, stores them exactly once.

### When the database is out of reach

- `OutageExecutionStrategy` never retries. It turns a transient failure into `DatabaseUnavailableException`, an `InvalidOperationException` with a message for the operator, so screens show it like any rejected operation.
- When a `SaveToFile` fails that way, the change stays in memory and the workspace stores it in the background as soon as the database answers (`DataStorageService.StoreRetryInterval`). It is lost only if the application restarts first.
- `AuthService` keeps the last confirmed session for `OutageTolerance` (15 minutes), so a short outage does not end anyone's work. Nobody new can sign in meanwhile, and revocations apply once the database is back.
- `MainLayout` wraps each screen in an `ErrorBoundary`: an unhandled error replaces that screen, not the session.
- `wwwroot/js/reconnect.js` covers the other outage, between the browser and the server. It retries by itself and reloads the page when the server restarted.

The complete rewrite (`PersistSnapshotLocked`) remains for first initialization, legacy import, and demo resets. The comparison still walks the loaded history in memory, so its cost grows slowly with it (about 40 ms with 9,000 sales on a development machine).

When neither `ConnectionStrings:Default` nor `DATABASE_URL` is set, `DatabaseInitializer` logs an informational notice and `TenantStorageAccessor` delegates to the local `data.json` `DataStorageService` singleton (used for unconfigured local development and standalone harness scripts).

## Verification

Run automated unit and relational migration tests:

```powershell
dotnet build GastroApp.sln
dotnet test GastroApp.sln --no-build
```

Tests marked `[PostgresFact]` need a disposable PostgreSQL server and are skipped without it; each one creates and drops its own database. CI (`.github/workflows/ci.yml`) always runs them:

```powershell
$env:GASTROAPP_TEST_POSTGRES = "Host=localhost;Port=5432;Username=postgres;Password=YOUR_PASSWORD"
dotnet test GastroApp.sln --filter "ConcurrentOperationsTests|ConcurrentCatalogTests"
```

Verify Docker publish asset integrity and existing regression harnesses:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-publish-assets.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-auth-isolation.ps1
```

## Dates and business day

`BusinessClock` gives Argentine wall-clock time on any server; do not use `DateTime.Now` or `DateTime.Today` for business data. Moments (sales, refunds, cash, stock, counts, recipes) are Argentine time without a kind in memory and UTC in PostgreSQL: `GastroDbContext` converts every `DateTime` whose name does not end in `Utc`. `...Utc` properties are UTC on both sides and are shown through `BusinessClock.FromUtc`. Calendar dates (`Invoice.Date`, `DailySummary.Date`, `FiscalDocument.CaeExpiresAt`) are stored with their day unchanged; add new ones to `UseBusinessTimeForOperationalDates`.

`BusinessOperationalSettings.BusinessDayStartHour` (0 to 12, default 0) sets when the business day starts. The daily summary, the closing summary of the register and the date filter of the sales history count a sale made before that hour on the previous day. Stock and cash-session filters use calendar dates.
