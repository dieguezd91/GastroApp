# Cash register sessions and movements

## Collection points

`BusinessOperationalSettings.CashPoints` lists the places that charge at the same time (default: **Caja principal**). Each point has at most one open session (`CashRegister.PointName`, unique index `IX_CashRegisters_SingleOpenPerPoint`), with its own movements, count and closing summary. The closing summary covers the sales of that session only.

`CashTerminal` (scoped) holds the point of the device. `CashPointSelector` on `/cash` and `/sales` changes it and stores it in the `mandil_cash_point` cookie, which `_Host` passes to `App` when the page loads; it only shows with two or more points, and `/sales` disables it while the cart has items. A missing or removed choice falls back to the first point. `SaleService` and `CashRegisterService` always use the session of their terminal (`DataStorageService.RegisterAt`), so refunds and cancellations take the cash from the point that returns it. `CurrentCashRegisterId` is only the last opened session. A point with an open session cannot be removed or renamed.

An operator has one active POS cart per point. Two devices of the same operator at the same point still share the stored cart: the last one to save wins.

## Sessions

A register is a persisted session, not today's sales total. `DataStorageService.CashRegisters` owns the canonical objects; `CurrentCashRegisterId` selects the open or latest closed session and `CurrentCashRegister` resolves that same object. `CashRegisterService` opens and closes sessions, computes the drawer view through storage, and records the existing daily sales summary separately through `SaleService`.

### Responsible and handover

`OpenCashForm` opens the register of the device from `/cash`, and also from `/sales` and the account panel when it is closed and the user has `ManageCash`. It suggests `BusinessOperationalSettings.DefaultOpeningCash`. `CashRegister.OpenedByUserId/OpenedByUsername` records who opened the session. `CashRegisterService.Receive` changes the responsible without closing it: the person who receives the cash signs in, enters the counted cash in **Relevo de caja** and confirms. It needs `ManageCash`, rejects the current responsible, rejects a count made against an outdated balance and requires a reason for any difference. The balance does not change, so a difference is recorded in the handover and still shows in the final count.

Handovers are appended to `CashRegister.HandoversJson` and never edited; `CashRegister.Responsible` is the last receiver, or who opened. They are listed in the session detail of `/cash/history`. The responsible is informative: other users can still sell at that point. Sessions opened before this existed show **Sin registro**.

## Drawer calculation

For a given register ID, expected cash is `InitialAmount + Sale + Income - Expense - Withdrawal - Refund - SaleCancellation`, using only movements with that register ID. `GetCashInflow` sums Sale and Income movements for that register. A movement has a positive amount and a stable ID/type (`Sale=0`, `Income=1`, `Expense=2`, `Withdrawal=3`, `Refund=4`), timestamp, register ID and optional sale/user/username/reason. Successful cash checkouts create automatic Sale movements; administrators can also append Income, Expense and Withdrawal from `/cash`. Cash applied to the sale, not received tender or change, is counted. Noncash and zero-total checkouts still link to the open register but do not add a movement.

Open rejects a negative amount and a second open session at the same collection point; close rejects invalid counts. Both request an immediate JSON save. Close requires a detailed cash count (see [Cash count (arqueo) and close](#cash-count-arqueo-and-close)); it stores the expected amount and the counted total as the final amount on the same session, stores the count itself, and appends a `DailySummary` whose completed-today sales total/count/top product are **not** drawer inputs. Summary shows the stored closed-session difference separately from current completed sales. Cancelling a sale changes today's completed metrics and restores its exact stock snapshot, but never removes or reverses the original money movement or recomputes a past closed summary. Returning money is a separate operation, see [Refunds](#refunds); advanced reconciliation is out of scope.

## Cash count (arqueo) and close

Closing a session requires a detailed physical count; no manual final amount or unvalidated close path exists (`Close(decimal)` was removed). `CashRegisterService.Close(CashCountRequest, actor)` is the only close.

### Line rules

`CashCountCalculator` is the single owner, shared by `PreviewCount`, `Close` and JSON loading. A line has a positive decimal denomination, a non-negative integer quantity and `Subtotal = Denomination × Quantity`. Denominations cannot repeat by decimal value (`1000` and `1000.00` collide); at most 100 lines are accepted. Arithmetic is checked: subtotal, total or difference overflow is rejected (“El conteo supera el límite permitido.”). An empty list or all-zero quantities count as zero. `PreviewCount(lines, expected)` is pure, returning detached read-only lines, counted/expected/difference and an `Exact | Surplus | Shortage` outcome.

### Review token and stale detection

`GetCountReview()` (open current session only) returns a value-equality record: register ID, expected amount (from the session movements, never from the UI), movement count and last movement ID. Any new movement changes it, so an Income of X followed by an Expense of X is detected even though the expected balance is unchanged. `Close` recomputes the token and throws `CashCountReviewOutdatedException` (an `InvalidOperationException` carrying `Current`) when it differs. The page keeps its snapshot until the user presses **Actualizar saldo esperado**, or until a stale `CloseCash` adopts `Current`; either way it leaves the confirmation step and requires a new review.

### Close contract

Validation order: non-null request; live Admin actor (same helper as manual movements: stored ID/username/password hash and Admin role on actor and stored user, `UnauthorizedAccessException` otherwise); current register exists, is open, matches `Review.RegisterId` and has no count; stale check; line validation and totals; reason; zero confirmation; `Confirmed`. A nonzero difference needs a non-blank trimmed reason; a counted amount of zero needs `ZeroCountConfirmed`; `Confirmed` must be true. Top product and today's totals are computed before mutating. A single mutation block then sets `FinalAmount`, `ExpectedAmount`, `IsOpen = false` and `CloseDate`, appends the `CashCount` (same timestamp, stored user ID/username, detached lines, trimmed reason or `null`) and the `DailySummary` (now with `CashRegisterId`), and requests one `SaveToFile`. Every rejection leaves registers, movements, counts, summaries, counters and persisted bytes unchanged. No compensating movements are created, `Difference = FinalAmount − ExpectedAmount` is unchanged, and sales, payments, cancellation and manual-movement rules are untouched.

### Stored count

There is one `CashCount` snapshot per closed register in `DataStorageService.CashCounts`: register ID, `CountedAt`, user ID/username, lines, expected, counted, difference and optional reason. `DailySummary.CashRegisterId` links the summary to its session and is `null` for legacy summaries. `GetCount(registerId)` returns a detached deep copy, or `null` for historical registers without a count.

Loading rejects with `InvalidDataException`: explicit `CashCounts` null, a null entry, null `Lines` or a null line, an unknown or duplicate register ID, a count on an open register, an invalid line (denomination ≤ 0, negative quantity, duplicate denomination, wrong subtotal), `CountedAmount` different from the sum of subtotals, `Difference` different from counted − expected, or a mismatch with its register (`FinalAmount` ≠ counted or `ExpectedAmount` ≠ expected). Arithmetic is checked. A missing property is an empty list, and closed registers without counts stay valid. Repeated loads replace the collection.

### Page flow

The **Contar y cerrar la caja** card lists the bills in use, so the operator only types how many there are of each; **Otro billete o monedas** adds rows with a free value (blank rows ignored; partial or unparseable rows show inline errors), a per-row subtotal from `PreviewCount`, **Total contado**, the reviewed **Esperado en caja**, a **Faltante**/**Sobrante**/**Exacto** difference label and a reason field marked mandatory when the difference is nonzero. Razor only parses raw text. **Cerrar caja** rechecks the circuit Admin, rows, reason and staleness, then opens the **Confirmá el cierre · Caja #N** dialog (counted, expected, difference and reason; not light-dismissable) with a required “Confirmo que el efectivo contado es cero” checkbox when the count is zero; **Confirmar cierre definitivo** calls `CloseCash` and **Volver a editar** closes the dialog. Any edit requires a new review. Count-flow errors use a dedicated `countError`, rendered inside the card; `cashError` remains for open/movement errors. Success stays on `/cash`, clears the form, shows “Caja cerrada.” and links to the day summary without a forced reload. A closed current session shows **Arqueo registrado** (responsible, date, expected, counted, labelled difference, reason or “Sin motivo (cierre exacto)”, denomination breakdown). A historical closed register shows “Esta caja se cerró sin arqueo detallado.” with only its stored expected/final/difference, and no invented responsible or breakdown.

## Registered receipts by payment method

`CashRegisterService.GetCurrentPaymentSummary()` derives a detached `CashPaymentSummary` for the canonical current register, **open or closed**. It uses only `Sale.Payments[].Amount` from sales with that exact `CashRegisterId`. All six methods appear in enum order (including zero), followed by `RegisteredTotal`. Dates, completed/cancelled status, tender, change, initial funds and manual movements are not aggregation inputs. Cancelled receipts remain registered; the cash returned by a cancellation is reported as refunded (see [Refunds](#refunds)). Completed daily sales and available drawer cash retain their separate contracts above.

The query never persists derived totals or mutates sales, counters, sessions or movements. The summary, rows and warnings have getter-only properties; both collections are detached read-only copies. Decimal precision follows existing sale calculations without rounding. Numeric amounts are nullable specifically to distinguish unavailable results from valid zero receipts.

### Completeness and messages

| `State` | Numeric values | Spanish UI meaning |
|---|---|---|
| `NoSession` | Six zeros and total zero | “Sin sesión de caja seleccionada”; no attribution. Global warnings can still appear. |
| `Complete` | All valid selected-session receipts, including zero | “Resumen completo para esta sesión.” |
| `Partial` | Valid selected-session sales only | “Resumen parcial: revisá las advertencias.” Invalid sales are excluded whole; global gaps also prevent claiming completeness. |
| `Unavailable` | All six amounts and total **null** | “Resumen no disponible”; decimal overflow suppresses every numeric total, not just the overflowing row. |

Warnings expose a typed `Reason`, `Count`, Spanish `Message` and `IsGlobal`. Each excluded sale reports its first detected reason; counts group those reasons, not individual allocations. An aggregate overflow counts the sale that triggered it. `Unavailable` takes priority over partial warnings; validation continues to report other gaps.

| Warning reason | Meaning / message content |
|---|---|
| `UnlinkedHistoricalSales` | **Global** historical sales without a register link, never attributed by date or guessed tender. They do not add amounts to this session. |
| `UnattributedInvalidSales` | **Global** null sale records with no identifiable session. |
| `InvalidSaleItems` | Null/empty item list, null item, nonpositive quantity, negative price or invalid line/sale discount; the total cannot be trusted. Current catalog eligibility is not rechecked for history. |
| `InvalidPayments` | Null collection/allocation, unknown or duplicate method, nonpositive amount. |
| `MissingPayments` | Positive-total sale with no payments. |
| `AllocationMismatch` | Allocations do not equal the model's final discounted total exactly; zero-total sales must have an empty payment list. |
| `ArithmeticOverflow` | Sale-total calculation, allocation sum, method aggregate or registered total exceeded decimal capacity; **all totals unavailable**. |

Receipt validation lives in the cash service, reusing discount rules and model monetary properties, not Razor formulas or checkout tender validation. Missing, insufficient or otherwise malformed historical tender is ignored, including tender on noncash methods. A valid zero-total sale with an empty payment list is complete. An invalid selected sale contributes **none** of its payments even if an earlier allocation was valid. Invalid sales linked to other registers do not affect the selected session; unlinked warnings intentionally cover the entire stored sales collection.

The Admin `/cash` section is titled **Cobros registrados por medio de pago**. It displays all rows and the total, explicit completeness feedback, and warning messages/counts. Opening metadata identifies the current open or closed session. Each render resolves the current canonical pointer and recalculates the summary, so navigation, rerender and existing local cash callbacks use fresh values without changing manual-entry or close behavior. No polling or new cross-circuit broadcasts are added; another circuit's changes become visible at the next existing render/navigation, not through a new real-time guarantee.

## Session history

`/cash/history` (**Historial de cajas**) is an Admin-only, read-only view of every stored session, linked from the side menu and from `/cash`. `/cash/history/{registerId}` selects one session by its stable ID; the route integer is the only selector, never a date or a list position.

### Service queries

`GetMovements(registerId)` and `GetPaymentSummary(int? registerId)` hold the rules previously inlined in the current-session methods; `GetCurrentMovements()` and `GetCurrentPaymentSummary()` now delegate to them with the canonical current ID and keep their contracts (empty list / `NoSession` without a session). `GetCount(registerId)` is reused unchanged.

`GetHistory(CashHistoryFilter, actor)` and `GetHistoryDetail(registerId, actor)` first revalidate the live Admin actor with the same helper as manual movements and close (`UnauthorizedAccessException` otherwise). They return getter-only read models from `Models/CashRegisterHistory.cs` with detached read-only collections:

| Model | Contents |
|---|---|
| `CashHistoryFilter` | Optional inclusive opening-date range (compared by calendar day), `All`/`Open`/`Closed`, page, page size. A start after the end is rejected (“La fecha inicial no puede ser posterior a la fecha final.”). |
| `CashHistoryPage` | Entries ordered by `OpenDate` descending then ID descending; total count and pages (0 when empty). Page size is clamped to 1–50 and the page to the valid range. |
| `CashHistoryEntry` | ID, dates, status, initial amount, `ExpectedAmount`, `CountedAmount`, `Difference`, `HasCount`, `AmountsUnavailable`. |
| `CashHistoryDetail` | Entry, movements, payment summary, count copy (or `null`) and copies of the `DailySummary` records whose `CashRegisterId` equals the ID. |

A closed entry uses the values stored at close: `ExpectedAmount`, `FinalAmount` as counted amount and the stored `Difference`; nothing is recalculated from current sales, so a sale cancelled after the close leaves those amounts unchanged. An open entry computes expected cash from its movements now and has no counted amount or difference. Overflow in either calculation yields `null` and `AmountsUnavailable`, shown as “No disponible” instead of a number. A missing ID (including ≤ 0) returns `null`. Neither query saves, allocates IDs, changes counters or `CurrentCashRegisterId`, or mutates stored objects.

### Page

Filters apply only on **Aplicar filtros** and reset to page 1; **Anterior**/**Siguiente** page through 10 rows. **Ver detalle** navigates to the session route; the component rechecks the circuit Admin on initialization, every route change and every callback, and passes a freshly resolved actor to the service. The detail shows general data, the ledger (automatic **Venta (automático)** versus **Ingreso/Gasto/Retiro manual**, with legacy fallbacks for missing responsible or reason), registered receipts with the `/cash` state and warning texts, the count or “Esta caja se cerró sin arqueo detallado.”, and the linked summary or a notice that none is linked. Legacy summaries without `CashRegisterId` are never attributed by date. Unknown IDs show “No existe una caja con el ID …”. The data is a snapshot taken on load; another circuit's changes appear on the next navigation or filter action.

### Limits

Filtering and paging run in memory over the shared collection; this is adequate for the prototype JSON store but not an indexed query. Receipt warnings for unlinked historical sales remain global, as on `/cash`. A session with more than one linked summary (not produced by the current close) lists all of them. No editing, deletion, reopening, export, bank reconciliation or statistics are provided.

## Refunds

A sale refund (rules in [Sales.md](Sales.md#seller-refunds-and-sales-history)) returns money by payment method. Only its **cash** part touches the drawer: `SaleService.Refund` appends one automatic `CashMovementType.Refund` outflow (positive amount, linked to the original `SaleId`, with the refunding Admin and the reason) to the **current open register** and counts it as a subtraction in expected cash. `Refund` movements are never entered manually (`AddManualMovement` still accepts only Income, Expense and Withdrawal).

- **Closed registers stay untouched.** A refund of a sale that belongs to an already closed register is booked in the register that is open now. The earlier close, its count, its stored expected/final amounts and its `DailySummary` are not rewritten; the sale keeps its original `CashRegisterId`, so the correction is an identifiable, separate operation linked to the sale.
- **No open register, no cash refund.** The command is rejected before any mutation (`Debe haber una caja abierta para devolver efectivo.`). It is also rejected when the cash amount exceeds the available expected cash of the open register, or when the balance or the movement counter would overflow.
- **Noncash refunds** (card, transfer, Mercado Pago, other) create no movement; the refund record stores the open register ID (or none) as the register that booked it.
- **Payment summary.** `CashPaymentRow.RefundedAmount`/`NetAmount` and `CashPaymentSummary.RefundedTotal`/`NetTotal` expose, per method, the refunds booked to the register (by the register that recorded them, not by the sale's register) and the resulting net. Registered receipts (`Amount`, `RegisteredTotal`) never change: they are what was collected. Overflow makes the refunded and net figures unavailable (`null`, shown as "No disponible") rather than approximate. `/cash` and `/cash/history/{id}` render the table as **Medio de pago · Importe registrado · Devuelto · Neto** with a total row, keeping the **Cobros registrados por medio de pago** title and the registered figures unchanged; the `Devolución` movement is also listed as an outflow (−) in the ledger. The day-level report (gross, discounts, cancellations, refunds, net) is on `/summary`, see [Sales.md](Sales.md#daily-report-gross-discounts-cancellations-refunds-and-net-s13).

### Cancelled sales

Voiding a sale returns the cash it put in a drawer, following the same rules as a cash refund: `SaleService.Cancel` appends one automatic `CashMovementType.SaleCancellation` outflow to the **current open register**, linked to the sale, with the responsible user and the reason. It is rejected before any mutation without an open register (`Debe haber una caja abierta para anular una venta cobrada en efectivo.`) or when the amount exceeds its available cash. Closed registers are not rewritten. The amount is added to the cash `RefundedAmount` of the register that paid it. Sales without cash need no open register, create no movement and leave the refunded figures unchanged.

## Manual movement boundary

`CashRegisterService.AddManualMovement(type, amount, reason, actor)` owns manual entries. It accepts only Income, Expense and Withdrawal, a positive decimal amount, a required trimmed reason and the current canonical open session. Expense and Withdrawal cannot exceed that session's available expected cash; spending exactly the available balance is allowed. There is no new rounding rule.

The Spanish `/cash` form resolves a fresh actor from its scoped `AuthService` and rechecks Admin on every click, not just page initialization. The singleton cash service never captures authentication state. At the trusted in-process command boundary it independently validates the actor against the live stored user: positive ID, nonblank username/password hash, matching username and password hash, and Admin role on both actor and canonical user. This is not a credential-authenticating public API; a future remote entry point needs its own authentication boundary. See [Authentication.md](Authentication.md).

Before allocating an ID or changing state, the command checks the expected-balance arithmetic, the gross Sale + Income inflow for an Income entry, and movement-counter capacity. Gross inflow can overflow even when withdrawals leave expected cash small. Rejection changes neither ledger nor counters and requests no save. After validation, the server constructs ID, local timestamp, current session ID and canonical responsible-user snapshots, sets `SaleId = null`, appends once and requests the existing `SaveToFile`. The command offers no editing or deletion of previous rows.

`GetCurrentMovements()` returns a read-only collection of detached copies for the current session, including automatic Sale entries and a current closed session. Mutating a returned model cannot change historical ledger objects. With no session it returns an empty collection. Existing storage collections and `GetCurrent()` retain their older mutable contracts; this is not a global immutability redesign.

The page lists ID, date, Spanish type, signed amount, responsible snapshot, reason and optional sale ID. Missing legacy responsible/reason fields display explicit fallbacks rather than invented audit data. Successful submission clears amount/reason, confirms the entry and rerenders balance and ledger in the submitting circuit without a reload. Invalid raw decimal text cannot reuse an earlier accepted amount; Spanish errors retain the form values for correction. No cross-circuit refresh broadcast is introduced.

## Idempotency (`P12`)

- `CashMovement`, `CashCount`, and `CashCountRequest` support `ClientOperationId` (`Guid?`). Both `CashRegisterService.RecordManualMovement(..., Guid? clientOperationId)` and `CashRegisterService.Close()` reject `Guid.Empty` and compare `OperationFingerprint.ForCashMovement` / `OperationFingerprint.ForCashClose` hashes before mutating registers, movements, counts, or summaries.
- Identical retries replay idempotently (even after `Close` has already closed the session); conflicting payloads reusing the same `ClientOperationId` throw `InvalidOperationException`.

## JSON compatibility and identity

JSON persists `CashRegisters`, `CashMovements`, `CashCounts`, `CurrentCashRegisterId`, `NextCashRegisterId`, and `NextCashMovementId`. Loading recovers register, movement, and sale next counters from the larger of their saved values and the maximum existing IDs plus one. Duplicate/nonpositive IDs, exhausted IDs/counters, null session or movement entries, invalid movement references or types, multiple open sessions, or a pointer to a nonexistent session fail loading clearly instead of silently reassigning linked identities. A legacy file containing only `CurrentCashRegister` imports that one session (ID 1 when the old field had no ID or ID 0); negative IDs fail and positive IDs are preserved. Canonical sessions with ID 0 are never repaired. If `CashRegisters` is present, it wins even when empty; the old object is never imported again. Missing pointer selects the open session or the latest closed session by opening date (then ID). Repeated loads replace these collections rather than duplicating imported sessions. Legacy files without `CashCounts` load with an empty list, and `DailySummary.CashRegisterId` stays null for legacy summaries. Historical sales without `CashRegisterId` remain null: no link, tender, or movement is guessed from old sales or old expected-cash values.

## Limits

This is single-process, prototype-level JSON persistence. `SaveToFile` logs write failures rather than guaranteeing disk durability; ingredient deductions may perform intermediate saves before the final sale/snapshot/movement save. Failed deduction leaves earlier writes and an unreliable sale snapshot, but no cash movement. Mutable shared collections have no locking or transaction rollback; callers must not infer durable atomic checkout from a normal return. Manual entry uses the same logged-save-failure mechanism: UI confirmation acknowledges in-memory registration, not guaranteed disk durability. Concurrent validation and writes are not atomic. The stale-review check is optimistic and in-process, not a lock: validation and the close mutation are not atomic against concurrent writers, and nothing is pushed across circuits; another circuit sees the stale alert on its next render or when it confirms. Refund movements follow the same limits. Ledger editing/deletion, history editing and advanced reconciliation remain out of scope.

## Verification

Run from the repository:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-payment-summary.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-cash-movements.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-cash-count.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-auth-isolation.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-cash-history.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-sales-refunds.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-sales-history.ps1
dotnet build
```

The dependency-free payment harness checks six individual methods, zero/mixed/discounted/precise receipts, Amount versus tender, session identity/dates, global historical warnings, whole-sale rejection, all overflow paths, cancelled receipts, manual/initial exclusions, read-only nonmutation, save/reload, closed/current-pointer lifecycle and render-tree refresh. It uses a new retained OS-temp fixture and checks the authorized live project/data hashes before and after. It does not prove real browser layout, accessibility or cross-circuit rendering; those remain independent browser verification work.

The dependency-free cash harness references the application in a retained OS-temp fixture; storage construction and JSON reads/writes run only in that scratch working directory. It checks signs, exact cash caps, actor/session/input rejection, both overflow paths, counter exhaustion, rejection without mutation, detached projections, audit and ID reloads, legacy JSON, direct component callbacks and sale/cancellation/close regressions. Both live project/data hashes are checked before and after. Direct callbacks and source assertions do not prove browser rendering: independently verify the form, responsive ledger, success/error display and two-circuit behavior in an isolated browser fixture.

The cash-count harness uses the same retained OS-temp fixture and live-hash guard. It checks line rules and overflow, exact/surplus/shortage closes, reason and confirmation rules, actor/session rejection without mutation, stale detection (including +X/−X), two-admin attribution, save/reload, legacy and corrupted `CashCounts` JSON, record consistency, payment/sale regressions and renderer-less `/cash` callbacks. Direct callbacks do not prove browser layout.

The cash-history harness uses the same fixture and hash guard. It checks empty/one/many sessions, ordering ties, filters, paging clamps, per-register movements and receipts (individual, mixed, cancelled), exact/surplus/shortage counts, legacy sessions without counts, linked versus unlinked summaries, open versus closed values, unknown IDs, actor rejection including live demotion, overflow, nonmutation, save/reload, and renderer-less `CashHistory` callbacks across anonymous, Employee, Admin and two circuits. Its scratch project sets `LangVersion=12.0` and `RollForward=LatestMajor` so it runs on machines without a .NET 7 runtime.
