# Mandil Commercial Website

Standalone static marketing site for **Mandil** (the commercial brand for GastroApp), decoupled from the ASP.NET Core / Blazor Server application.

## Brand Identity & Design System

- **Brand Name:** Mandil
- **Slogan:** *"Tu receta clara. Tu negocio en orden."*
- **Logo Assets:**
  - `assets/mandil-mark.svg` — Geometric apron silhouette whose straps form an "M", with warm amber pocket accent; includes native `prefers-color-scheme: dark` adaptation for browser tab favicons.
  - `assets/mandil-logo.svg` — Horizontal lockup (mark + `Mandil` wordmark).
- **Palette ("Bone & Graphite"):** Natural bone light mode (`#f3f1ec` / `#faf9f6`), neutral carbon-graphite dark mode (`#111317` / `#1d222b`), deep burgundy primary (`#881337` / `#fb7185`), warm amber spark accent (`#b45309` / `#f59e0b`).
- **Typography & Geometry:** `Space Grotesk` + `Inter`, zero capsule/pill shapes (`4px–8px` crisp rectangular geometry).

## Structure

- `index.html` — 5-section scannable commercial landing (`Hero`, `#recetas` simulator, `#rubros` photo + modality tabs, `#planes` 3-tier pricing + collapsible feature catalog, `#preguntas` closed FAQ) with canonical, `hreflang="es-AR"`, Open Graph/Twitter Cards, and JSON-LD `@graph` (`Organization`, `WebSite`, `SoftwareApplication`, `FAQPage`).
- `robots.txt`, `sitemap.xml`, `llms.txt` — Search engine & AI citation (GEO) metadata targeting `https://mandilapp.com/` for Argentina (`es-AR`, `ARS`, `ARCA`).
- `_headers`, `.assetsignore` — Cloudflare Workers Static Assets / Pages security & cache headers, excluding `README.md` from public serving.
- `assets/mandil-mark.svg`, `assets/mandil-logo.svg` — Vector SVG logo and favicon.
- `assets/hero-entrepreneur.jpg`, `assets/entrepreneur-mobile.jpg` — Daylight photography of independent food entrepreneurs.
- `styles/{tokens,base,components,sections}.css` — Cascade-layered stylesheets with native `light-dark()` and `container-type: scroll-state`.
- `scripts/main.js` — Progressive-enhancement JS (two-state theme toggle, scroll-hide header fallback, responsive popover navbar, tabs, billing toggle, native `<dialog>`, deferred validation, margin simulator).

## Business Model & Pricing (`#planes`)

3-tier launch/founder pricing model centered on standardized recipes as the acquisition hook (12-month price guarantee for early entrepreneurs):
- **Recetas y Costos** (`$ 6.900/mes`, `$ 5.500/mes` annual): 30-day free trial for first-time accounts (no card required).
- **Local en Marcha** (`$ 19.900/mes`, `$ 15.900/mes` annual): POS offline, automatic stock deduction, cash count, ARCA e-invoicing included, QR menu, and delivery.
- **Salón y Producción** (`$ 34.900/mes`, `$ 27.900/mes` annual): Tables, mobile waiter app (no tablets), KDS/printers, batch production, channel margins, and owner mobile dashboard.

## Lead Capture (Web3Forms)

The trial request form (`#early-access-form`) posts JSON directly to [Web3Forms](https://web3forms.com/#start) (`https://api.web3forms.com/submit`) with honeypot spam protection (`botcheck`), timeout handling, and inline error feedback.

To activate email delivery:
1. Generate a free public `access_key` at https://web3forms.com/#start using the email address where you want to receive leads.
2. Replace `REPLACE_WITH_WEB3FORMS_ACCESS_KEY` in `website/index.html` (`<input type="hidden" name="access_key" value="...">`).

## Local Preview & Deployment

```bash
python -m http.server 4173 --directory website
```

Deploy `website/` directly to Cloudflare Pages, Netlify, or GitHub Pages (publish directory: `website`, no build step).
