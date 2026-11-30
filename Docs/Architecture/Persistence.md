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
| Atomic creation | `TenantService.CreateBusinessAsync` runs inside `BeginTransactionAsync` | Creating a business and its main branch succeeds or rolls back together |

## Transitional Coexistence

While sales and cash register sessions remain served by `DataStorageService` (`data.json`) until F0.4, catalog/stock/recipe/purchasing EF Core migrations and `PostgresCatalogAndPurchasingStore` are ready in `GastroDbContext`. Domain model EF-only fields carry `[JsonIgnore]` so `data.json` snapshots remain unchanged. When neither `ConnectionStrings:Default` nor `DATABASE_URL` is set, `DatabaseInitializer` logs an informational notice and leaves JSON persistence untouched.

`AddGastroPersistence` intentionally encapsulates `IDbContextFactory<GastroDbContext>` and `TenantService` registration so `Program.cs` keeps existing circuit-isolation test contracts intact while business services migrate slice by slice.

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
