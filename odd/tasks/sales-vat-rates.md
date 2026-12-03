# Sales VAT rates and Factura B legend
Objective: issue ARCA sales vouchers with the right IVA per alícuota and print the Ley 27.743 legend on Factura B.
Branch `feat/sales-vat-rates` (from `main` 99a23c0). Delivery: work-unit commits; no push/merge without user approval. Runner: `dotnet test GastroApp.sln`.

## Specs
- S1: Each product carries an IVA rate from `FiscalRules.VatRates`, default 21 %, editable in the product form; invalid rates are rejected.
- S2: Checkout snapshots the product's rate onto each sale line (JSON fallback and PostgreSQL). Legacy lines without a rate count as 21 %.
- S3: Factura A/B and Nota de Crédito A/B send one `AlicIva` per rate to ARCA WSFEv1, with `ImpNeto`/`ImpIVA` equal to their sums; a sale-level discount is prorated across rates; credit notes for partial refunds use the refunded lines' rates. Factura C / NC C stay without IVA.
- S4: Printed Factura B and Nota de Crédito B to final consumers show "Régimen de Transparencia Fiscal al Consumidor (Ley 27.743)" and "IVA Contenido: $ X" (RG 5614/2024) instead of a net/IVA split; Factura A shows the net and the IVA of each rate.
- S5: An EF Core migration adds the columns: existing products get 21 %, existing sale lines stay null (legacy = 21 %).
- Assumption (to confirm with an accountant): bread and bakery goods made only with wheat flour and sold unpackaged are 10.5 % (Ley 26.151); the shop chooses each product's rate.

## Tasks
- T1 (S3, inline): pure per-rate breakdown + WSFE `AlicIva` per rate. Status: done (RED: compile failure on missing API; GREEN: SalesVatRatesTests S3_*).
- T2 (S1, S2, S5, inline): product rate, sale-line snapshot, persistence, migration `20261203171342_AddSalesVatRates`, product form. Status: done (GREEN: S1_*, S2_*, S5_*; CatalogImport keeps rate: RED observed without the fix, then GREEN).
- T3 (S3, S4, inline): fiscal service uses the breakdown; receipt legend for B, per-rate IVA for A. Status: done (GREEN: S3_FiscalService_*, S4_*).
- Route evidence: one coupled change (T3 depends on T1/T2); no writer trigger, all inline. Risk: item 1 (migration) → independent verifier at the end.

## Log
- L1 (2026-12-03, user): "Haz esta tarea aquí: “Fix sales VAT rates and Factura B legend”"
- L2: Brief: `ArcaProtocol.ComputeAmounts` always uses total/1.21, so every Factura A/B is issued at 21 %; bread/facturas de panadería are 10.5 % (Ley 26.151). Printed Factura B lacks the RG 5614/2024 "IVA Contenido" legend. Purchases already support per-line rates.
- L3: Design: rate lives on `Product.VatRate`, snapshotted to `SaleItem.VatRate` at checkout; `FiscalDocument` keeps only totals and the per-rate lines are recomputed from the immutable sale/refund lines when authorizing and printing (no new fiscal table).
- L4: Shared-code check: `ProductService.Update` now copies `VatRate`, so every caller that builds a new `Product` had to pass it; `Products.razor` ToggleActive and `CatalogImportService` updates now keep the stored rate (regression pinned in `CatalogImportTests`). Pre-existing, out of scope: CSV import updates also replace a product's option groups with none.
- L5: Evidence: `dotnet build GastroApp.sln` 0 warnings; `dotnet test GastroApp.sln` 151/151 passed. Not verified in the running app UI (product form select).
- L6: Independent verifier on cc527c9: S1/S5 PARTIAL (B1: model `HasDefaultValue(21)` made EF store 0 % as 21 % in PostgreSQL; B2: product form select did not match numeric(5,2) values like 21.00), S2 PASS (JSON), S3 PASS with advisory A1 (rounding remainder on the last rate overshot the total by 1 cent in rare large-discount cases), S4 PASS.
- L7: Correction batch: model default removed (migration still backfills 21; snapshot/designer updated, `has-pending-model-changes` clean); form binds through `FiscalRules.VatRateKey`; remainder goes to the largest rate with a cent-total fallback. Regression tests added (zero-rate bridge round trip, key matching, deterministic overshoot, seeded fuzz); B1 and A1 tests observed failing on the old code. Suite 155/155 on rerun.
- L8: Recheck of ddd714e by the verifier: B1, B2, A1 PASS (0 % survives bridge insert/update, migration backfills 21 on legacy rows, keys match scale-2 values, 300k-case fuzz and cent-total stress clean). Added the backfill and cent-total cases as tests.
- L9: `Capa1HardeningRegressionTests...NeverDeadlock` (5 s wall-clock guard) timed out in some full runs on this branch but passed 4/4 on `main`: the new CPU-heavy tests competed with it. `SalesVatRatesTests` now runs in a non-parallel xUnit collection; full suite 157/157 in 6 consecutive runs.
- L10: Native review (lenses risk + reliability, consent granted) on the committed range main..cbf5269: approved, acknowledged (lineage review-33f0f005fd80381b). Advisory only: R1-001 (unknown product falls back to 21 %; checkout already rejects missing products) and R3 (cancellation credit note scales to sale.Total; unreachable because `SaleService.Cancel` rejects sales with refunds, so targetTotal == sale.Total).
- L11: Next step: merge into `main` only with the user's approval (deploy runs the migration in production). Product form not checked in a running browser session.
