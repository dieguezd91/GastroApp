# Mandil Commercial Website

Standalone static marketing site for **Mandil** (`https://mandilapp.com/`), decoupled from the ASP.NET Core / Blazor Server application.

## Brand Identity & Design System

- **Brand Name:** Mandil
- **Slogan:** *"Tu receta clara. Tu negocio en orden."*
- **Palette:** Natural bone daylight surfaces (`#f3f1ec` / `#faf9f6`), deep burgundy primary (`#881337`), warm amber spark accent (`#b45309` / `#f59e0b`), Space Grotesk + Inter.
- **Product Screenshots:** Real Mandil UI screenshots (`assets/screen-recetas.webp`, `assets/screen-pos.webp`, `assets/screen-arqueo.webp`, plus `assets/og-mandil.png`).

## Structure

- `index.html` — Commercial landing aligned to the 30-day free **Recetas y Costos** trial, interactive margin simulator, real product screenshots showcase, clickable rubro directory, transparent ARS + IVA pricing with annual total disclosure & cancellation policy, 6 real customer FAQs, and 3-field assisted onboarding modal (`< 24 hs hábiles`).
- `rubros/{cafeterias,rotiserias,panaderias,hamburgueserias,bares,viandas-delivery}/index.html` — 6 dedicated Argentine SEO rubro landing pages.
- `terminos/index.html`, `privacidad/index.html`, `contacto/index.html` — Terms of service, Argentine Ley 25.326 Privacy Policy (with AAIP notice), and contact/support page (`contacto@mandilapp.com`). Legal entity / CUIT / WhatsApp placeholders are clearly marked for owner completion.
- `robots.txt`, `sitemap.xml`, `llms.txt` — Search engine & AI citation (GEO) metadata for `https://mandilapp.com/`.
- `_headers`, `.assetsignore` — Cloudflare Workers Static Assets security & cache headers, excluding `README.md`.
- `styles/{tokens,base,components,sections}.css` & `scripts/main.js` — Zero-build CSS & progressive-enhancement JS.

## Business Model & Pricing (`#planes`)

All prices are net in ARS **+ IVA (21 %)** with launch pricing locked for 12 months and no lock-in cancellation:
- **Recetas y Costos** (`$ 6.900 + IVA/mes`, `$ 5.500 + IVA/mes` billed annually at `$ 66.000 + IVA`): 30-day free trial (no card).
- **Local en Marcha** (`$ 19.900 + IVA/mes`, `$ 15.900 + IVA/mes` billed annually at `$ 190.800 + IVA`): POS offline, automatic stock deduction, cash count, and **ARCA e-invoicing included**.
- **Salón y Producción** (`$ 34.900 + IVA/mes`, `$ 27.900 + IVA/mes` billed annually at `$ 334.800 + IVA`): Tables, mobile waiter PIN access, kitchen/bar KDS, and batch production.

## Local Preview

```bash
python -m http.server 4173 --directory website
```
