# PostgreSQL Persistence & Multi-Tenant Root

GastroApp is migrating incrementally from single-file JSON persistence (`data.json`) to PostgreSQL with Entity Framework Core (`Npgsql.EntityFrameworkCore.PostgreSQL`), introducing multi-business (`Business`) and multi-branch (`Branch`) tenant boundaries from the root up.

## Quick path

Configure PostgreSQL locally with .NET user-secrets (never commit secrets into `appsettings.json`):

```powershell
dotnet user-secrets init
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
| Business uniqueness | `Businesses.Slug` normalized (`[a-z0-9-]+`, 2–64 chars), unique index | Stable URL/tenant identity across deployments |
| Branch invariants | Unique `(BusinessId, Code)`, filtered unique index `IX_Branches_BusinessId_SingleMain` (`"IsMain" = true`), `DeleteBehavior.Restrict` | Guarantees at most one main branch per business and prevents accidental cascade deletion |
| Catalog, recipes & purchasing (`P1`, `P10`, `P11`) | `ProductCategories`, `Products` (`RecipeId` FK `Restrict`), `Recipes`, `RecipeIngredients`, `Ingredients`, `StockMovements`, `StockCounts`, `StockCountLines`, `Suppliers` (filtered unique `(BusinessId, Cuit)`), `Invoices` (`Status`, `ReplacesInvoiceId`), `InvoiceItems`, `InvoiceTaxes` | Full multi-tenant isolation, stable product–recipe linkage, and ACID stock/cost reconciliation in `PostgresCatalogAndPurchasingStore` |
| Sales, cash, refunds & idempotency (`P1`, `P12`, `D1`) | `CashRegisters` (`IX_CashRegisters_SingleOpenPerBranch`), `CashMovements`, `CashCounts`, `CashCountLines`, `DailySummaries`, `Sales` (`RecordedOffline`, `ClientRecordedAt`), `SaleItems` (`HasStockConsumptionSnapshot`), `SalePayments`, `SaleStockConsumptions`, `SaleRefunds`, `SaleRefundLines`, `SaleRefundPayments`, `IdempotencyRecords` | ACID POS/cash/refund workflows in `PostgresSalesAndCashStore`, exact nullable snapshot preservation, and duplicate prevention via unique `(BusinessId, OperationScope, ClientOperationId)` |
| Server-saved POS carts (`P5`) | `PosCartDrafts` (`IX_PosCartDrafts_ActivePerOperator`, `IX_PosCartDrafts_BusinessId_ClientOperationId`), `PosCartDraftLines` | `IPosCartStore` (`PostgresPosCartStore` / `InMemoryPosCartStore`) persists active operator carts and suspended branch drafts with their `ClientOperationId` across Blazor reconnects |
| Atomic creation | `TenantService.CreateBusinessAsync` runs inside `BeginTransactionAsync` | Creating a business and its main branch succeeds or rolls back together |

## Runtime Cutover & Transitional Fallback

When `ConnectionStrings:Default` or `DATABASE_URL` is configured:

1. `AddGastroPersistence` registers `DataStorageService.CreatePostgresBacked()`, `PostgresSalesAndCashStore`, and `PostgresWorkspaceBridge` (keeping `Program.cs` DI registration structure intact).
2. `DatabaseInitializer.InitializeIfConfiguredAsync` applies EF Core migrations (`Data/Migrations/`), ensures the default business and owner exist, and delegates workspace initialization to `PostgresWorkspaceBridge`.
3. On an empty PostgreSQL tenant workspace (tracked by a `workspace_init` marker in `IdempotencyRecords`), `PostgresWorkspaceBridge` imports legacy `data.json` read-only once if present, or seeds demo data in PostgreSQL without writing any JSON file to disk.
4. `DataStorageService.SaveToFile()` and `ResetAll()` route directly through `PostgresWorkspaceBridge` inside explicit database transactions (advancing Npgsql identity sequences when running against PostgreSQL) and never read or write `data.json` at runtime.

When neither `ConnectionStrings:Default` nor `DATABASE_URL` is set, `DatabaseInitializer` logs an informational notice and `DataStorageService` runs against local `data.json` (used for unconfigured scratch fixtures and standalone harness scripts).

## Verification

Run automated unit and relational migration tests:

```powershell
dotnet build GastroApp.sln
dotnet test GastroApp.sln --no-build
```

Verify Docker publish asset integrity and existing regression harnesses:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-publish-assets.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-auth-isolation.ps1
```
