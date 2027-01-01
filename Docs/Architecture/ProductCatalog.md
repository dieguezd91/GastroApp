# Product catalog and category contract

## Ownership and identity

`ProductService` owns product CRUD and category assignment validation. `ProductCategoryService` owns category CRUD and name validation. Both use the singleton `DataStorageService`; `Program.cs` registers both services as singletons.

- A `ProductCategory` has an integer `Id` and a `Name`.
- `Product.CategoryId` is nullable: `null` means **Sin categoría**. A product has at most one category.
- `Product.VatRate` is the alícuota de IVA (percent) used when a Responsable Inscripto invoices the product through ARCA: one of `FiscalRules.VatRates`, default 21 %, validated by `ProductService.Add`/`Update` (`Elegí una alícuota de IVA válida para el producto.`). The product form shows it as **Alícuota de IVA**; activation toggles and CSV import updates keep the stored rate (the CSV has no rate column, new imported products get 21 %). The `Products.VatRate` column defaults to 21 for existing rows.
- `Product.IsActive` is a persisted boolean, defaulting to `true` for new products. Deactivation preserves product identity, category assignments, and sale history; it prevents new checkout rather than deleting the product.
- Relationships use category IDs, not names. Renaming a category preserves its ID and product assignments.
- Adding a category allocates an ID from `GetNextProductCategoryId()`. The service trims names, rejects blank names, and rejects duplicates using `StringComparison.OrdinalIgnoreCase` after trimming both names.
- Updating a category applies the same validation, excluding its own ID. Updating or deleting an unknown category ID is a no-op.
- Deletion is rejected with `InvalidOperationException` while any product refers to the category. Administrators must first change or remove those assignments; deletion never cascades to products.
- Product add/update accepts `null` or an existing category ID. A nonexistent ID raises `ArgumentException` before changing the stored product.

`ProductCategoryService.GetAll()` and `GetById()` return copies so form edits do not bypass category validation. `ProductService.GetAll()` returns the stored product list, and `GetById()` returns the stored product reference; the product page explicitly copies fields into its editing model before saving.

## JSON persistence and legacy compatibility

`DataStorageService` reads and writes `data.json` relative to the process working directory using `System.Text.Json`.

- Saved state includes `ProductCategories`, `NextProductCategoryId`, and each product's optional `CategoryId` alongside the existing collections and counters.
- Older product JSON without `CategoryId` deserializes with `null`.
- Older product JSON without `IsActive` retains the model initializer's `true` value during `System.Text.Json` deserialization. Explicit `false` values remain inactive; serialization includes `IsActive` with the other product properties. No data-file migration is required.
- A missing or null `ProductCategories` collection loads as an empty list. No default categories are seeded.
- On load, the category counter is at least 1, at least the saved counter when present, and greater than every loaded category ID.
- Successful product and category add/update/delete operations call `SaveToFile()`.

This is not a transactional store. Save/load exceptions are caught and logged by `DataStorageService`; the UI does not receive a durable-write acknowledgment. Validation does not repair dangling IDs already present in externally modified JSON. Writes from terminals of the same business run one at a time (see [Persistence.md](Persistence.md)); two people editing the same product do not get a conflict warning, the last save wins.

## Administration and authentication

- `/product-categories` exposes category creation, listing, renaming, and deletion with Spanish validation feedback from the service.
- Its initialization and CRUD callbacks check circuit-scoped `AuthService`: unauthenticated users redirect to `/login`, and non-admin users redirect to `/unauthorized`, without forced reload.
- Categories are the second tab of the unified catalog view (**Productos y categorías**, routes `/products` and `/product-categories`); the sidebar entry stays active on both. See [UserInterface.md](UserInterface.md#tabbed-views).
- `/products` checks current Admin permissions at initialization and again before form/CRUD actions. Its form supports assigning/changing a category or selecting **Sin categoría** to remove the assignment; the list displays the category name or **Sin categoría**. Category choices refresh when loading products or opening a form, and after an invalid assignment error.
- Product deletion asks for confirmation in a dialog before calling `ProductService.Delete`. Saving with a blank name or a price of zero or less shows an inline banner (**Ingresá un nombre para el producto.** / **Ingresá un precio mayor a cero.**) instead of returning silently; service errors (for example an unknown category) use the same banner.
- The form asks for name, price and category; everything else (cost, recipe, variants, VAT, public menu) is under **Más datos**, open when editing. A category can be created from the same field, and **Crear y cargar otro** saves and leaves an empty form ready.
- The product form exposes an **Activo (disponible para la venta)** checkbox for creation and editing; new forms start active. The list shows **Activo** or **Inactivo**. Editing copies `IsActive` into the separate form model, and `ProductService.Update()` copies it back before saving.

These are application-level component checks, not ASP.NET authorization policies or authorization inside the catalog services. [Authentication.md](Authentication.md) defines circuit-isolated identity, live role/stale-user checks and circuit-preserving navigation; catalog business data remains shared.

## Recipe link (`P10`) and cost sync

Products support an explicit optional `Product.RecipeId` foreign key (`null` when unlinked):

- When `Product.RecipeId` is set, both `ProductService` (cost drift & `SyncCostFromRecipe`) and `SaleService` (POS availability & checkout stock deduction) resolve the recipe strictly by `Id == Product.RecipeId.Value`, so renaming either the product or the recipe never breaks costing or stock deduction.
- `ProductService.Add` and `Update` validate `RecipeId` (nonexistent ID throws `ArgumentException("La receta seleccionada no existe.")`), and `RecipeService.Delete` blocks deleting any recipe referenced by `Product.RecipeId` (`InvalidOperationException`).
- When `Product.RecipeId` is `null` (legacy data), both services preserve the exact ordinal name fallback (`Recipe.Name == Product.Name`).
- Stock deduction divides each recipe ingredient quantity by `Math.Max(recipe.Yield, 1)` per sold unit, matching `Recipe.UnitCost` (cost per portion).
- `/products` exposes an optional recipe selector (`ProductService.GetAvailableRecipes()`) and displays a linked-recipe badge.

`Product.Cost` is entered manually and can drift from the recipe cost. `ProductService` offers a read-only check and a one-click sync:

- `GetRecipeCostDrift(product)` returns `RecipeCostDrift(RecipeCost, ProductCost, HasDrift)` or `null` when there is no matching recipe or the recipe has no calculated positive `UnitCost`. `RecipeCost` is `Recipe.UnitCost` (total cost / yield, i.e. cost **per portion**). `HasDrift` is true when the product has no saved cost or the two figures differ at **cent precision** (rounded away from zero to two decimals).
- `SyncCostFromRecipe(productId, actor)` sets **only** `Product.Cost` to that unit cost and saves once. It throws `InvalidOperationException` (`El producto no existe.` / `El producto no tiene una receta con costo calculado.`) leaving state untouched, and rejects a non-live-Admin actor through `RequireLiveAdmin` when an actor is given.
- `/products` shows the warning **Costo desfasado** (saved cost versus recipe cost) under the product name with **Sincronizar costo** and a note that the match is by exact name; nothing renders when there is no drift. Nothing is synchronized automatically, and recipe costs are never written back from the product.

Verify with `scripts/verify-recipe-cost-sync.ps1` (scratch fixture; covers the drift rule, cent precision, sync rejections without mutation, persistence and the page wiring).

## Point of sale boundary

`/sales` still requires authentication, allows both roles, and only exposes selling when the cash register is open.

- The category filter starts at **Todos** and name search starts empty. The visible catalog includes only active products matching both the selected category and the name search. Search uses a trimmed substring with `StringComparison.OrdinalIgnoreCase` and updates as the user types.
- Category options come from `ProductCategoryService.GetAll()`; empty categories remain selectable and show an empty-results message.
- **Sin categoría** is offered only when the loaded product list contains a product with `CategoryId == null`.
- Availability, category ID/null assignment, and name search compose as an `IEnumerable<Product>` projection. Filtering does not replace the stored list, remove cart lines, change quantities/prices/totals, clear validation errors, or reload the page. **Todos** still excludes inactive products; an empty match shows the existing empty-results message.
- Filters and `currentSale` are independent component-local state. Adding a product creates a quantity-one line or increments the existing line, and ignores inactive products. Each line supports increment, decrement, direct integer editing, and removal; decrementing one removes the line without assigning zero.
- Direct edits are parsed before assigning `SaleItem.Quantity`. Blank, noninteger, out-of-range, zero, and negative input is rejected with Spanish feedback, retaining the previous quantity and restoring its displayed value. Increment at `int.MaxValue` is rejected rather than overflowing. Valid cart mutations clear stale validation feedback; rejected edits preserve the valid cart. Subtotals and totals remain derived from the existing `SaleItem`/`Sale` properties.
- `SaleService.ValidateStock()` first rejects empty carts, missing products, inactive products, and nonpositive quantities. `SaleItem.Quantity` is an integer, so fractional quantities cannot be represented. Eligibility checks resolve each line's `ProductId` against the current catalog, even if the product was deactivated or deleted after being carted, and run even without stock services.
- After eligibility checks, the existing recipe-name-based stock validation runs unchanged. `SaleService.Add()` repeats the same validation and throws `InvalidOperationException` on failure before assigning a sale ID/date, registering the sale, or deducting stock. Calling `Add()` directly cannot bypass eligibility or the existing stock checks. The POS's existing pre-check displays validation feedback without clearing the cart.
- Before checkout the POS also blocks products whose recipe stock cannot cover one more unit, counting what the cart already reserves (`SaleService.GetAvailability` / `GetMaxQuantity`, see [Sales.md](Sales.md#pos-availability-stock-pre-block)). Blocked tiles are `aria-disabled` and name the missing ingredient; the filters above are unaffected.
- Sale lines retain their existing product ID, name, price, and quantity; categories do not alter sale history or the existing name-based product-to-recipe stock linkage.

Category options are loaded on POS initialization. There is no catalog change notification subscription or automatic cross-circuit refresh; navigating back to the page reloads its options. Product references remain shared through the existing service behavior.

## Where a product is sold (`M02`)

- `Product.SoldIn` says where it is offered: everywhere, only in the store (counter, tables and QR menu) or only to pick up and deliver. The screens leave it out, and `OrderService` and `SaleService` reject it if it arrives anyway.
- `Product.TakeawayPrice` is the price of the orders to pick up or deliver; without it they pay `Price`. `Product.ForTakeaway()` gives the product with that price, so surcharges of its options are added the same way.
- A bulk price update changes both prices. The CSV import leaves them as they are.

## Bulk price update (`M02`)

`ProductService.PreviewBulkPriceUpdate` and `ProductService.ApplyBulkPriceUpdate` adjust product prices in bulk (`BulkPriceUpdateRequest`):

- **Scopes & filters:** All products (`BulkPriceCategoryScope.All`), a single category (`SpecificCategory`), or uncategorized products (`Uncategorized`), optionally filtered to `OnlyActive = true`.
- **Rounding & atomicity:** Supports exact cent rounding (`0`) or ARS multiples (`10`, `50`, `100`, `500`, `1000`). Validation checks percentage bounds (`> -95%`, `<= +1000%`, non-zero), valid category/rounding step, non-empty match, and positive resulting prices for every matched product before mutating any price or calling `SaveToFile()` once.
- **Authorization & UI:** Enforces `AppModule.RecipesAndCosts` and live `Permission.ManageCatalog`. `/products` exposes an **Actualizar precios** modal with live margin preview.

## CSV catalog import (`M01+M21`)

`/settings/import` (`Pages/CatalogImport.razor` + Scoped `CatalogImportService` + `CsvParser`) supports initial onboarding from spreadsheets without external packages:

- **Format:** Zero-dependency RFC-4180 parser stripping UTF-8 BOM, auto-detecting `;` (Argentine Excel) or `,`, supporting quoted fields and Argentine decimal commas, normalized Spanish headers, max 2,000 rows and 1 MB upload limit.
- **Supported imports:**
  - `Ingredients` (`ManageStock`): normalizes unit aliases (`kg`, `gr`, `lt`, `ml`, `unidad`), enforces zero initial stock (`CurrentStock == 0m`), and blocks unit changes on existing ingredients that already have stock or movements.
  - `Suppliers` (`ManagePurchasing`): validates CUIT check digits (`FiscalRules.TryNormalizeCuit`) and IVA condition (`ResponsableInscripto`, `Monotributista`, `Exento`).
  - `Products` (`ManageCatalog`): auto-creates missing `ProductCategory` records once per unique name, requires positive prices, and supports `Skip` or `Update` duplicate policies. `Update` changes only name, price, cost, category and active state; the recipe link and option groups of the existing product are kept (the CSV has no columns for them, and `ProductService.Update` replaces whatever it receives).

## Advanced recipes (`M14`: preparation waste, unknown-cost diagnostics, and subrecipes)

`RecipeService`, `SaleService`, `ProductService`, and `InvoiceService` support full `M14` costing and consumption:

- **Preparation waste (`WastePercent`):** `RecipeCostMath` validates `[0, 100)` percentages on `Recipe.WastePercent` (preparation/portioning loss reducing `EffectiveYield = Yield × (1 - WastePercent / 100)`), `RecipeIngredient.WastePercent`, and `RecipeSubRecipe.WastePercent` (`gross = net / (1 - WastePercent / 100)`). Both `RecipeService.CalculateCosts` and `SaleService` recursive stock deduction/POS availability use the exact same `RecipeCostMath` formulas.
- **Nested subrecipes (`RecipeSubRecipe`):** A recipe can reference other recipes in portions with optional waste. `RecipeService` enforces direct and transitive cycle prevention (`DependsOn`), blocks deleting any recipe referenced as a subrecipe, updates dependent parent recipes automatically on child `Update`, and recalculates all recipes in topological order (`RecalculateAllCosts()`), triggered also on new invoice receipts (`InvoiceService.Add`). `SaleService` expands nested subrecipes recursively and aggregates shared ingredients per sale line and checkout batch.
- **Unknown-cost diagnostics & margin alerts:** `Recipe.HasUnknownCost` and `RecipeService.GetCostDiagnostics` flag missing/deleted ingredients, incompatible units, missing invoice prices, and uncosted subrecipes (propagating upward to parent recipes and surfaced on `/recipes` and `ProductCostDrift` on `/products`). `PurchasingIntelligenceService` detects ingredient price hikes and transitively flags affected recipes and active products falling below target margin (`< 30%`).

## Product variants & add-ons (`M02`, `M03`)

`Product` supports optional `List<ProductOptionGroup>` (`OptionGroups`), each containing `ProductOptionItem` entries:

- **Group & item rules (`ProductOptionRules`):** Groups declare `Name`, `IsRequired`, `AllowMultiple`, `MaxSelections`, and `SortOrder`; items declare `Name`, `PriceDelta` (can adjust the base `Product.Price`), `IsActive`, and `SortOrder`. `ProductService.Add`/`Update` validate group/item names, disallow duplicate group/option names, reject negative resulting prices (`Product.Price + minDelta < 0`), and deep-clone groups via `ProductOptionRules.CloneGroups`.
- **Catalog editor & persistence:** `/products` exposes an inline **Variantes y agregados** builder inside the product modal (and preserves `OptionGroups` across both edits and `ToggleActive`). PostgreSQL persists groups and options in `ProductOptionGroups` and `ProductOptionItems` (`PostgresWorkspaceBridge`), while local mode serializes them in `data.json`.
- **Business operational config (`M01+M21`):** `BusinessSettingsService` also manages `BusinessOperationalSettings` (`UpdateOperationalSettings`, `CalculatePaymentFee`, `CalculateChannelFee`, `GetSetupChecklist`) at `/settings/business` (`Pages/BusinessSettingsPage.razor`), persisted per tenant in `Businesses.OperationalSettingsJson` and `data.json`.
