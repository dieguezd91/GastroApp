# Tier 1 Closure — Bloque A: Team, Bulk Price Update & CSV Import
Branch: `feat/tier1-team-bulk-import` (from `main`)
Scope: Close Tier 1 operational & onboarding adoption gaps without EF Core schema migrations: Team & Permissions UI (`M18`), Bulk Price Update (`M02`), and CSV Catalog Importer (`M01+M21`).

## Specs
- **S1 (Team & Permissions — `M18` `/settings/team`):** Add `ResetPasswordAsync` (revoking active sessions) and `SetPinAsync` (4–6 digit PIN) to `TenantUserService` with Owner-vs-Manager hierarchy protection; add Scoped `TeamService` (pure async, `Permission.ManageTeam` + `PlanAccessService.RequireActivePlan()`, safe JSON fallback); add `Pages/TeamSettings.razor` and link in `NavMenu.razor` / `MainLayout.razor`.
- **S2 (Bulk Price Update — `M02` in `/products`):** Add `BulkPriceCategoryScope`, `BulkPriceUpdateRequest`, `BulkPricePreviewItem`, and `BulkPriceUpdateResult` in `Models/BulkPriceUpdate.cs`; add `PreviewBulkPriceUpdate` and atomic `ApplyBulkPriceUpdate` in `ProductService` (percentage increase/decrease, category scope, active-only toggle, ARS rounding step `{0, 10, 50, 100, 500, 1000}`, `ManageCatalog` + `AppModule.RecipesAndCosts`); add `"Actualizar precios"` modal with live margin preview in `Pages/Products.razor`.
- **S3 (CSV Catalog Importer — `M01+M21` `/settings/import`):** Add zero-dependency RFC-4180 `CsvParser` (UTF-8 BOM, `,` / `;` auto-detect, quoted fields, normalized headers, max 2,000 rows); add Scoped `CatalogImportService` (`Ingredients` with zero initial stock and unit-change lock, `Suppliers` with CUIT/IVA validation, `Products` with category auto-creation, `Skip`/`Update` policy, live role & `AppModule.RecipesAndCosts` gating); add `Pages/CatalogImport.razor` with downloadable templates, 1 MB `<InputFile>` preview, and execution summary; link in `NavMenu.razor` / `MainLayout.razor`.
- **S4 (Documentation & Independent Verification):** Update `Docs/Architecture/Authentication.md`, `Docs/Architecture/ProductCatalog.md`, and `IMPLEMENTED_FEATURES.md`; pass independent T5 high-risk verification plus full `dotnet build`, `dotnet test`, `verify-auth-isolation.ps1`, and `verify-publish-assets.ps1`.

## Tasks
- [x] **T1** (`S1`) — `TenantUserService` password reset / PIN methods, Scoped `TeamService`, `Pages/TeamSettings.razor`, nav/layout wiring, and `TeamManagementTests` | Route: inline | Commit: `b7ef888`
- [x] **T2** (`S2`) — `BulkPriceUpdate` models, `ProductService` preview/apply methods, `Pages/Products.razor` bulk price modal, and `BulkPriceUpdateTests` | Route: inline | Commit: `0ead368`
- [x] **T3** (`S3`) — `CsvParser`, `CatalogImportService`, `Pages/CatalogImport.razor`, nav/layout wiring, and `CatalogImportTests` | Route: inline | Commit: `de4a023`
- [x] **T4** (`S4`) — Update `Docs/Architecture/Authentication.md`, `Docs/Architecture/ProductCatalog.md`, and `IMPLEMENTED_FEATURES.md` | Route: inline | Commit: `1edcd19`
- [x] **T5** (`S1-S4`) — Independent verification of RBAC, tenant isolation, atomic pricing, CSV validation, and full suite | Route: delegated read-only verifier (`research` subagent; Verification trigger: Risk items 2, 3, 6) | Commit: `b7ef888..1edcd19`

## Log
- **L1:** User request: `"cerremos tier 1"` -> Confirmed scope: `"(Recommended) Arrancar ahora con Bloque A (Equipo + Precios masivos + Importación CSV) y al terminarlo seguir con Bloque B"`.
- **L2 (T5 Independent Verification — `65ef9e22-7175-40c7-83d9-862714c4f9da`):** Audited `TenantUserService`, `TeamService`, `Pages/TeamSettings.razor`, `BulkPriceUpdate`, `ProductService`, `Pages/Products.razor`, `CsvParser`, `CatalogImportService`, `Pages/CatalogImport.razor`, `NavMenu`/`MainLayout`, docs, and tests (`b7ef888..1edcd19`). Verifier confirmed `dotnet build` (0 warnings/errors), `dotnet test GastroApp.sln` (`114/114`), and `data.json` unchanged (parent also verified `verify-auth-isolation.ps1` 279/279 and `verify-publish-assets.ps1` PASS). Verdict: **PASS** across `S1`–`S4`.
