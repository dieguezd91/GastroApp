# GastroApp Commercial Website

Standalone static marketing site for GastroApp, decoupled from the ASP.NET Core / Blazor Server application.

## Design Direction

Dual-mode (**light + dark**) design tailored for **independent food entrepreneurs** in Argentina, breaking away from generic beige/terracotta templates:
- **Petrol & Lagoon** brand palette inspired by international hospitality POS leaders (**TouchBistro** midnight petrol `#061317` + signature teal `#00767E` / `#1FD1C5` + tangerine spark `#E55300` / `#FF7F38`, paired with **Square** / **Lightspeed** clean architectural neutrals).
- Native `color-scheme: light dark` and CSS `light-dark()` tokens with `prefers-color-scheme` fallbacks, FOUC-prevention inline head script, and a two-state theme toggle synced across tabs.
- Sunlit natural-daylight photography of real small-business owners (`assets/hero-entrepreneur.jpg` and `assets/entrepreneur-mobile.jpg`).
- Plain-spoken, jargon-free Argentine Spanish copy focused on leaving notebooks/Excel behind, knowing daily profit, running without expensive hardware, and keeping checkout running offline.

## Structure

- `index.html` — Single-page commercial landing covering the full launch vision documented in `Docs/Product/Matriz_Alcance_Lanzamiento.md`.
- `assets/hero-entrepreneur.jpg` — Bright 4:3 daylight photograph of an independent bakery/cafe owner (`fetchpriority="high"` LCP image).
- `assets/entrepreneur-mobile.jpg` — Bright 4:3 daylight photograph of mobile order-taking on a regular smartphone (`loading="lazy"`).
- `styles/tokens.css` — Dual-mode "Petrol & Lagoon" palette + `Space Grotesk` / `Inter` typography tokens, crisp rectangular radii (no capsule/pill shapes), and cascade layers.
- `styles/base.css` — Base typography, focus indicators, layout helpers, and accessibility utilities.
- `styles/components.css` — Responsive popover navbar, horizontal/vertical tabs, `<details>` accordion, native `<dialog>` modal, deferred form validation, and scroll-driven reveal enhancement.
- `styles/sections.css` — Bright split hero, everyday-problems interactive switcher, warm light margin-impact simulator, daylight photo split, modality tabs, hairline feature map, and pricing-ready commercial slot.
- `scripts/main.js` — Progressive-enhancement JS with feature-detected fallbacks.

## Local Preview

Serve `website/` with any static HTTP server:

```bash
python -m http.server 4173 --directory website
```

Then open `http://localhost:4173`.

## Business Model & Pricing (`#planes`)

The `#planes` section implements the 3-tier launch/founder pricing model centered on standardized recipes as the acquisition hook (12-month price guarantee for early entrepreneurs):
- **Recetas y Costos** (`$ 6.900/mes`, `$ 5.500/mes` annual): 30-day free trial for first-time accounts (no card required).
- **Local en Marcha** (`$ 19.900/mes`, `$ 15.900/mes` annual): POS offline, automatic stock deduction, cash count, ARCA e-invoicing included, QR menu, and delivery.
- **Salón y Producción** (`$ 34.900/mes`, `$ 27.900/mes` annual): Tables, mobile waiter app (no tablets), KDS/printers, batch production, channel margins, and owner mobile dashboard.

To adjust prices or annual discounts, update `data-price-monthly`, `data-price-annual`, `data-note-monthly`, and `data-note-annual` attributes directly in `index.html`.

## Connecting Lead Capture

Currently, the hero inline email form forwards valid emails into the early-access modal (`#early-access-form`), which validates client-side and saves submissions in `localStorage` under `gastroapp_early_access_leads`. To connect a real backend or form service (Formspree, Tally, Cloudflare Workers, webhook), replace the `localStorage` block inside `initEarlyAccessForm()` in `scripts/main.js` with a `fetch()` POST call.

## Static Deployment

Deploy `website/` directly to GitHub Pages, Cloudflare Pages, or Netlify with no build step required (publish directory: `website`).
