# Receipts, Thermal/A4 Printing & ARCA Electronic Invoicing

GastroApp supports operational receipt formatting, thermal (`58 mm` / `80 mm`) and `A4` browser printing with explicit `ORIGINAL` / `COPIA` reprint tracking, digital sharing (clipboard & WhatsApp), and non-blocking AFIP/ARCA WSAA/WSFEv1 electronic invoicing with deferred retry (`P8`, `P9`, `M12`, `M13`).

## Print Profiles, Reprint Tracking & Digital Sharing (`P8`, `M13`)

- **Configuration (`BusinessOperationalSettings` / `/settings/business`):**
  - `PaperWidth`: `Thermal58mm` (`58mm`), `Thermal80mm` (`80mm`, default), or `A4` (`210mm`).
  - `ReceiptFooterNote`: optional trimmed footer (up to 240 chars).
- **Reprint counter (`Sale`):**
  - `Sale` tracks `ReceiptPrintCount`, `LastReceiptPrintedAtUtc`, and `LastReceiptPrintedByUsername` (additive nullable/defaulted columns in migration `20261201184415_AddFiscalDocumentsAndReceiptTracking`).
  - `FiscalDocumentService.RecordSaleReceiptPrint(saleId, actor)` increments `ReceiptPrintCount` and marks prints after the first as `IsCopy = true` (`COPIA · REIMPRESIÓN #N`).
- **Formatting & XSS safety (`ReceiptDocumentFormatter` + `wwwroot/js/print-receipt.js`):**
  - Plain-text formatters cover completed sales (`FormatSaleTicketText`), cancellations (`FormatCancellationReceiptText`), and refunds (`FormatRefundReceiptText`).
  - `FormatPrintableHtml` HTML-encodes every dynamic string with `WebUtility.HtmlEncode`, embeds `@page { size: ... }` width rules, renders an `ORIGINAL` or `COPIA` banner, includes authorized CAE + ARCA QR URL when present, and prints via a hidden `<iframe>` (`printReceiptHtml`) without application chrome.
  - `BuildWhatsAppShareUrl` generates `https://wa.me/?text=...` alongside clipboard copy via `wwwroot/js/clipboard.js`.

## ARCA Electronic Invoicing (`P9`, `M13`)

- **Persistence (`FiscalDocument : IBranchScoped`):**
  - Stored in `FiscalDocuments` with unique index `(BusinessId, ClientOperationId)`, filtered unique index `(BusinessId, PointOfSale, VoucherType, VoucherNumber)` where `VoucherNumber` is non-null, and `(BusinessId, SaleId)`.
  - Synced in `DataStorageService` (JSON fallback, omitted cleanly on legacy files) and `PostgresWorkspaceBridge`.
- **Feature Flag & Configuration (`ArcaOptions` at `Fiscal:Arca` in `appsettings.json`):**
  - `Enabled` is `false` by default; `UseSimulatedHomologation` is `false` by default.
  - WSAA/WSFE secrets (`Fiscal:Arca:Token`, `Fiscal:Arca:Sign`) must be supplied only through `dotnet user-secrets` or environment variables — never committed to `appsettings.json`.
  - Per-tenant emitter fields live in `BusinessOperationalSettings` (`ArcaEmitterCuit` validated via `FiscalRules.TryNormalizeCuit`, `ArcaPointOfSale` `1..99999`, `ArcaEnvironment` `Homologation`/`Production`, `ArcaAutoQueueOnSale`).
- **Protocol (`ArcaProtocol`) & Client (`IArcaClient` / `ArcaHttpClient`):**
  - `ResolveVoucherType` maps `ResponsableInscripto` + CUIT (`DocType = 80`) -> `FacturaA`/`NotaCreditoA`, `ResponsableInscripto` + DNI/Consumidor Final -> `FacturaB`/`NotaCreditoB`, and `Monotributista`/`Exento` -> `FacturaC`/`NotaCreditoC`.
  - `ComputeAmounts` extracts 21% net/VAT (`Net = Round(Total / 1.21, 2)`, `Vat = Total - Net`) for A/B and keeps `Vat = 0` for C.
  - `BuildArcaQrUrl` encodes the ARCA v1 JSON payload (`https://www.arca.gob.ar/fe/qr/?p=...`).
  - Builds and parses WSAA `loginTicketRequest` XML and WSFEv1 `FECompUltimoAutorizado` / `FECAESolicitar` SOAP envelopes (`Resultado == "A"` or `"R"`).
- **Deferred Queue, Payment Decoupling & Anti-Duplicate Rules (`FiscalDocumentService`):**
  - Registered **Scoped** per circuit via `ITenantStorageAccessor` + `IArcaClient`.
  - POS checkout completes and records payments independently; fiscal failures, disabled environments, or network errors transition the `FiscalDocument` to `FiscalDocumentStatus.Pending` without blocking or duplicating payments.
  - Calling `QueueOrEmitForSaleAsync` on a sale that already has an `Authorized` invoice returns that existing document without calling `IArcaClient`.
  - `QueueOrEmitCreditNoteAsync` requires `Permission.CancelOrRefundSale` or `ManageFiscalSettings`, an `Authorized` invoice on the sale, and prevents duplicate authorized credit notes for the same `(SaleId, SaleRefundId)`.
  - `RetryPendingDocumentsAsync` (exposed on `/settings/fiscal`) retries all pending tenant documents in chronological order.

## Verification

```powershell
dotnet build GastroApp.sln --nologo
dotnet test GastroApp.sln --filter ReceiptsAndArcaTests --nologo
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-auth-isolation.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-publish-assets.ps1
```
