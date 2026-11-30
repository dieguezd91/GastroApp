# Mandil Commercial Website

Standalone static marketing site for **Mandil** (`https://mandilapp.com/`), decoupled from the ASP.NET Core / Blazor Server application.

## Single Source of Truth & Build

All HTML pages, `sitemap.xml`, and `llms.txt` are generated from centralized modules in `website/src/` (excluded from public Cloudflare hosting via `.assetsignore`):

- `src/site.config.mjs` — Brand metadata, URLs, Web3Forms config, pricing numbers, canonical CTA copy (`Pedir 30 días gratis` / `Pedir activación`), and **centralized legal/WhatsApp fields**. Any legal or WhatsApp block with an empty value is omitted automatically from generated HTML.
- `src/format.mjs` — Single ARS (`es-AR`, 0 decimals) currency and `+ IVA` non-breaking formatter (`\u00A0`).
- `src/rubros.data.mjs` — Per-rubro SEO metadata, hero visuals, tailored benefits, and 3 rubro-specific FAQs.
- `src/components.mjs` — Shared header/navigation, footer (including `Dar de baja`), assisted onboarding modal, zoomable AVIF/WebP crop `<picture>` helper, and native `<dialog>` lightbox.
- `src/build.mjs` — Generates all static pages, the browser modules `scripts/site-config.js` (client copy: contact email, activation SLA, default plan, form endpoint) and `scripts/format.js` (a copy of `src/format.mjs`) imported by `scripts/main.js`, and runs strict build assertions (fails on `[Completar`, breakable `$ ` or `+ IVA`, broken JSON-LD, missing nav/CTA/baja link, or cafeteria data leaking into non-cafeteria rubro pages).

### Rebuild after editing config or content

```bash
node website/src/build.mjs
```

### Local Preview

```bash
python -m http.server 4173 --directory website
```
