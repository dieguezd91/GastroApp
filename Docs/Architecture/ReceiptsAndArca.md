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
  - `FormatPrintableHtml` HTML-encodes every dynamic string with `WebUtility.HtmlEncode`, embeds `@page { size: ... }` width rules, renders an `ORIGINAL` or `COPIA` banner, includes the authorized CAE and the ARCA QR code as an image when present, and prints via a hidden `<iframe>` (`printReceiptHtml`) without application chrome.
  - `BuildWhatsAppShareUrl` generates `https://wa.me/?text=...` alongside clipboard copy via `wwwroot/js/clipboard.js`.

## ARCA Electronic Invoicing (`P9`, `M13`)

- **Persistence (`FiscalDocument : IBranchScoped`):**
  - Stored in `FiscalDocuments` with unique index `(BusinessId, ClientOperationId)`, filtered unique index `(BusinessId, PointOfSale, VoucherType, VoucherNumber)` where `VoucherNumber` is non-null, and `(BusinessId, SaleId)`.
  - Synced in `DataStorageService` (JSON fallback, omitted cleanly on legacy files) and `PostgresWorkspaceBridge`.
- **Feature Flag & Configuration (`ArcaOptions` at `Fiscal:Arca` in `appsettings.json`):**
  - `Enabled` is `false` by default; `UseSimulatedHomologation` is `false` by default.
  - The certificate of the provider (`Fiscal:Arca:HomologationCertificate`, `Fiscal:Arca:ProductionCertificate` and their `...Password`) must be supplied only through `dotnet user-secrets` or environment variables — never committed to `appsettings.json`. See [Sign in to ARCA](#sign-in-to-arca-wsaa).
  - Per-tenant emitter fields live in `BusinessOperationalSettings` (`ArcaEmitterCuit` validated via `FiscalRules.TryNormalizeCuit`, `ArcaPointOfSale` `1..99999`, `ArcaEnvironment` `Homologation`/`Production`, `ArcaAutoQueueOnSale`).
### Sign in to ARCA (WSAA)

`ArcaAccess` signs in with one certificate of the provider, which serves every business that authorized it. The business is identified in each call by its own CUIT.

- ARCA gives a ticket for about 12 hours and refuses another one while it is valid. The ticket is therefore shared by everybody and stored in `ArcaAccessTickets`, encrypted with a key derived from the certificate. Backups and exports of a business leave it out.
- A failed sign in is not repeated for 1 minute (failure of ARCA) or 5 minutes (rejection). The vouchers stay pending with the reason.
- The log warns when the certificate has less than 30 days left.

Certificate, once per environment:

```bash
openssl genrsa -out mandil.key 2048
openssl req -new -key mandil.key -subj "/C=AR/O=<name>/CN=mandil/serialNumber=CUIT <provider CUIT>" -out mandil.csr
# Homologation: upload the CSR in WSASS and authorize the service «wsfe».
# Production: upload it in «Administración de Certificados Digitales», and link the alias to «Facturación Electrónica» in «Administrador de Relaciones».
openssl pkcs12 -export -inkey mandil.key -in mandil.crt -out mandil.p12
base64 -w0 mandil.p12   # Fiscal__Arca__ProductionCertificate, with Fiscal__Arca__ProductionCertificatePassword
```

Each customer delegates «Facturación Electrónica» to the provider's CUIT and creates a point of sale for web services. `/settings/fiscal` shows them the steps, with the CUIT of the certificate. Until then ARCA answers error 600 («No aparecio CUIT en lista de relaciones») and the vouchers wait.

Tested against a simulated ARCA only. The request is signed with SHA-1 because the WSAA specification asks for it. Still to confirm in homologation: the whole flow, and the TLS handshake of its servers from the production image.

### Vouchers

- **Protocol (`ArcaProtocol`) & Client (`IArcaClient` / `ArcaHttpClient`):**
  - `ResolveVoucherType` maps `ResponsableInscripto` + a customer with CUIT that is Responsable Inscripto or Monotributista -> `FacturaA`/`NotaCreditoA`, `ResponsableInscripto` + any other customer -> `FacturaB`/`NotaCreditoB`, and `Monotributista`/`Exento` -> `FacturaC`/`NotaCreditoC`.
  - `ComputeVatBreakdown` splits an A/B voucher total into one `FiscalVatLine(Rate, Net, Vat)` per alícuota from `(rate, gross)` parts: the parts are scaled to the voucher total (so a sale-level discount is prorated), each rate's share is rounded to cents and the last rate takes the remainder, and `Net = Round(Share / (1 + Rate/100), 2)`, `Vat = Share - Net`. C vouchers return no lines (the whole total is net, `Vat = 0`). `BreakdownForSale` uses the sale lines' `SaleItem.EffectiveVatRate` (the rate snapshotted at checkout; legacy lines without one count as 21 %) and `BreakdownForRefund` uses the rate of each refunded line. `ComputeAmounts` (single 21 % split) remains for callers that only have a total.
  - `FECAESolicitar` sends one `AlicIva` per line (`Id` 3 = 0 %, 9 = 2,5 %, 8 = 5 %, 4 = 10,5 %, 5 = 21 %, 6 = 27 %), with `ImpNeto`/`ImpIVA` equal to their sums; a request without `VatLines` keeps the legacy single 21 % entry.
  - Rates come from `Product.VatRate` (one of `FiscalRules.VatRates`, default `FiscalRules.DefaultSalesVatRate` = 21 %). Bread and bakery goods made only with wheat flour and sold unpackaged are 10,5 % (Ley 26.151); the shop chooses each product's rate and should confirm it with an accountant.
  - `CondicionIVAReceptorId` is sent in every voucher (RG 5616; ARCA rejects vouchers without it since December 2026): `CustomerVatCondition`, chosen in the receipt for a CUIT and Consumidor Final otherwise.
  - `CbteFch` is the day it is sent, not the day of the sale: ARCA rejects dates older than five days or earlier than its last voucher. It is kept in `FiscalDocument.IssuedOn`.
  - `BuildArcaQrUrl` encodes the ARCA v1 JSON payload (`https://www.arca.gob.ar/fe/qr/?p=...`).
  - Builds and parses WSAA `loginCms` and WSFEv1 `FECompUltimoAutorizado` / `FECAESolicitar` SOAP envelopes (`Resultado == "A"` or `"R"`).
- **Deferred Queue, Payment Decoupling & Anti-Duplicate Rules (`FiscalDocumentService`):**
  - Registered **Scoped** per circuit via `ITenantStorageAccessor` + `IArcaClient`.
  - POS checkout completes and records payments independently; fiscal failures, disabled environments, or network errors transition the `FiscalDocument` to `FiscalDocumentStatus.Pending` without blocking or duplicating payments.
  - **An answer that was lost:** ARCA may have authorized a voucher whose answer never arrived. `SentVoucherNumber` is stored before sending; the next attempt looks that number up (`FECompConsultar`) and keeps its CAE when customer and total match, and only otherwise takes a new number. While it is set, the customer of the document cannot change.
  - An error of the service (codes 500 to 601: outage, expired session, emitter that did not delegate) leaves the document pending. A rejection of the voucher itself marks it rejected.
  - A sale cancelled before it was invoiced is not sent.
  - Calling `QueueOrEmitForSaleAsync` on a sale that already has an `Authorized` invoice returns that existing document without calling `IArcaClient`.
  - `QueueOrEmitCreditNoteAsync` requires `Permission.CancelOrRefundSale` or `ManageFiscalSettings`, an `Authorized` invoice on the sale, and prevents duplicate authorized credit notes for the same `(SaleId, SaleRefundId)`.
  - `RetryPendingDocumentsAsync` (exposed on `/settings/fiscal`) retries all pending tenant documents in chronological order.
  - `FiscalDocument` stores only `NetAmount`/`VatAmount`/`TotalAmount`; `VatLinesFor` recomputes the per-rate lines from the immutable sale or refund lines each time a document is authorized or printed, so a retry sends the same split it stored.
- **Printed fiscal section (`ReceiptDocumentFormatter`):** Factura A / NC A show `Neto gravado` and `IVA {rate} %` per alícuota. Factura B / NC B show `Régimen de Transparencia Fiscal al Consumidor (Ley 27.743)` followed by `IVA Contenido: $ X` (RG 5614/2024) and no net/IVA split. C vouchers print no IVA.

## Verification

```powershell
dotnet build GastroApp.sln --nologo
dotnet test GastroApp.sln --filter ReceiptsAndArcaTests --nologo
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-auth-isolation.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify-publish-assets.ps1
```
