# Website Audit & Commercial Launch Fixes (`mandilapp.com`)
Branch `feat/commercial-website` (worktree `../commercial-website`, base `769590d`). Standalone static site in `website/`.
Delivery: work-unit commits on `feat/commercial-website` (no push/merge without user approval).

## Specs
- S1: Align hero copy and floating preview card to **Recetas y Costos** ("sabé si cada plato te deja plata") so the hero matches the 30-day free trial (`Recetas y Costos`, no POS sales/offline card in hero).
- S2: Unify **ARCA** messaging across the entire site (hero, benefits/pillars, pricing, FAQ, metadata) as included starting from **Local en Marcha** (plan 2), never contradicting between sections.
- S3: Point all live demo links from `https://gastroapp-a0no.onrender.com` to `https://demo.mandilapp.com` and replace `"Ver avance en vivo"` in the footer with product-ready copy (`"Ver demo"`).
- S4: Replace AI-looking stock photos with real product screenshots of Mandil: **receta con su costo**, **POS**, and **arqueo de caja** (optimized WebP + PNG OG image, proper `fetchpriority="high"` on LCP and `loading="lazy"` below the fold).
- S5: Simplify the signup/trial flow to honest assisted onboarding: reduce the form to 3 essential fields (nombre, correo, nombre del local + plan oculto/preseleccionado) and state explicitly what happens after submitting and in how much time (activation in under 24 business hours via email).
- S6: Add trust & legal pages/signals: **Términos y Condiciones** (`/terminos/`), **Política de Privacidad** aligned with Argentine **Ley 25.326** (`/privacidad/`), contact email `contacto@mandilapp.com`, visible legal/identity section with clearly marked placeholders for owner legal entity (`[Razón social / Titular]`, `[CUIT]`, `[WhatsApp]`) to be completed by the owner, and **no fabricated testimonials**.
- S7: Fix **Planes y precios**: state explicitly that listed prices (`$ 6.900`, `$ 19.900`, `$ 34.900`) are **netos + IVA (21 %)**; display the annual total clearly when switching to Anual; remove internal-sounding notes (`"Ofertas de upgrade desde Recetas"`, `"Ofertas al sumar salón o producción"`); eliminate the 4x repetition of `"Garantizado 12 meses"` (state once clearly); explain cancellation policy right in the pricing section.
- S8: Fix desktop layout bug in `"Subió un insumo"` (`.editorial-split`) by setting `align-items: start` so the benefits list aligns cleanly at the top instead of leaving a large gap beneath the title.
- S9: Fix navigation: remove the dark mode toggle button from the header (keeping clean light/system styling without wasting nav space); turn `"Tu rubro"` into real links to 6 dedicated SEO rubro pages (`/rubros/cafeterias/`, `/rubros/rotiserias/`, `/rubros/panaderias/`, `/rubros/hamburgueserias/`, `/rubros/bares/`, `/rubros/viandas-delivery/`).
- S10: Rewrite FAQ (and `FAQPage` JSON-LD) to answer the 6 real customer objections: (1) cómo se cancela, (2) cómo migrar desde otro sistema o Excel con historial, (3) cómo se configura el certificado de ARCA, (4) qué impresoras funcionan, (5) qué soporte hay, (6) qué pasa con mis datos si me voy.

## Tasks
- T1 (S4, inline): done (`10fe687`) — Captured real Mandil UI screenshots (`screen-recetas.webp`, `screen-pos.webp`, `screen-arqueo.webp`, `og-mandil.png`) and removed AI stock photos (`hero-entrepreneur.jpg`, `entrepreneur-mobile.jpg`).
- T2 (S1, S2, S3, S4, S5, S7, S8, S9, S10, inline): done (`4a3cda1`) — Overhauled `website/index.html`, `website/styles/{tokens,components,sections}.css`, and `website/scripts/main.js` (hero aligned to Recetas y Costos, unified ARCA from Local en Marcha, `demo.mandilapp.com` links, real product screenshot gallery, 3-field assisted onboarding < 24 hs hábiles, pricing + IVA 21% + prominent annual totals + cancellation strip, `.editorial-split` `align-items: start`, removed dark-mode toggle, linked rubros, 6 real FAQs, structured trust footer).
- T3 (S6, S9, inline): done (this commit) — Created 6 SEO rubro landing pages (`/rubros/{cafeterias,rotiserias,panaderias,hamburgueserias,bares,viandas-delivery}/index.html`), `/terminos/index.html`, `/privacidad/index.html` (Ley 25.326 + AAIP), and `/contacto/index.html` using `contacto@mandilapp.com` with clearly marked owner legal placeholders and zero fabricated testimonials.
- T4 (S2, S3, S6, S9, S10, inline): done (this commit) — Updated `website/sitemap.xml`, `website/llms.txt`, and `website/README.md`.
- T5 (S1–S10, inline + headless Chrome): done — Verified 17 routes HTTP 200, valid JSON-LD, zero forbidden legacy strings, zero broken images, zero console/network errors, desktop `.editorial-split` `align-items: start` (`topDelta: 0px`), annual toggle showing all 3 totals, 3-field modal prefill, and 0px mobile overflow.

## Log
- L1 (original user request):
  "hay que corregir todo esto en la web
  El hero vende algo que el trial no da. "Sabé cuánto ganás hoy" y la tarjeta con "Ventas de hoy" y "Offline listo" son cosas del POS (Local en Marcha). Pero lo que se prueba gratis es Recetas y Costos, que no registra ventas: el usuario entra esperando una cosa y prueba otra. Hay dos salidas: cambiar el hero a lo que hace el plan de costos ("sabé si cada plato te deja plata") o dar el trial de Local en Marcha.
  ARCA está explicado de tres formas distintas. El hero dice "después sumás ARCA", la sección de beneficios dice "ARCA incluida" y en los planes aparece recién en el segundo. Hay que elegir una versión y usarla en toda la página.
  La demo apunta a gastroapp-a0no.onrender.com. Muestra el nombre viejo y un subdominio de Render, que en plan gratuito tarda en despertar. Además, "Ver avance en vivo" en el footer da a entender que el producto no está terminado. Pasala a demo.mandilapp.com con datos de ejemplo cargados.
  No hay ni una captura del producto. Es una landing de software y no se ve el software. Además las fotos parecen generadas por IA, y eso le quita confianza. Poné capturas o GIFs reales de la receta con su costo, el POS y el arqueo.
  Registrarse cuesta más de lo que parece. Primero te pide el correo, después abre un formulario de 6 campos que termina en "Enviar solicitud". Eso suena a que alguien tiene que aprobarte, no a "empezar gratis". Lo ideal es que se den de alta solos con correo y contraseña y completen el resto adentro. Si la aprobación es manual, decí qué pasa después y en cuánto tiempo.
  Falta todo lo que da confianza: términos, política de privacidad (estás juntando datos personales y fiscales, así que entra la Ley 25.326), contacto, WhatsApp, razón social y quién está detrás. Tampoco hay testimonios. Aunque sean 2 o 3 locales piloto con nombre real, sirven.
  Planes y precios:
  No dice si los precios incluyen IVA.
  En el anual no muestra cuánto se paga en total.
  "Ofertas de upgrade desde Recetas" y "Ofertas al sumar salón o producción" parecen notas internas, no dicen nada.
  "Garantizado 12 meses" aparece 4 veces.
  No dice nada sobre cómo cancelar.
  Error de maquetación en escritorio: en "Subió un insumo", la lista de beneficios queda pegada abajo y deja un hueco grande debajo del título. Se arregla alineando las columnas arriba (align-items: start).
  Navegación: "Tu rubro" lleva a una fila de nombres que no son links y no tienen contenido. Si armás una página por rubro ("sistema para rotisería", "para cafetería"), también ganás búsquedas en Google. Y el botón de modo oscuro ocupa lugar en el menú sin aportar nada a la venta.
  Las preguntas frecuentes no responden las dudas reales:
  cómo se cancela;
  cómo migrar desde otro sistema o desde Excel con historial;
  cómo se configura el certificado de ARCA;
  qué impresoras funcionan;
  qué soporte hay;
  qué pasa con mis datos si me voy."
- L2 (user product decisions):
  - Hero/Trial: Alinear el hero a Recetas y Costos ("sabé si cada plato te deja plata") y mantener los 30 días gratis en ese plan (ARCA unificada como incluida desde Local en Marcha).
  - Precios e IVA: Precios netos + IVA (21 %).
  - Alta: Alta asistida honesta en la web — acortar el form a 3 campos y explicar explícitamente qué pasa después y el plazo (activación en menos de 24 hs hábiles).
  - Legales/contacto/testimonios: Armar Términos, Privacidad (Ley 25.326) y contacto usando `contacto@mandilapp.com` y sin testimonios por ahora, dejando los campos legales marcados para que el dueño complete razón social/CUIT/WhatsApp.
