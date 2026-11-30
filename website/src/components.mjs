import { SITE_CONFIG } from './site.config.mjs';
import { RUBROS } from './rubros.data.mjs';

export const NAV_ITEMS = [
  { id: 'recetas', label: 'Recetas' },
  { id: 'producto', label: 'El sistema' },
  { id: 'rubros', label: 'Tu rubro' },
  { id: 'planes', label: 'Planes' },
  { id: 'preguntas', label: 'Preguntas' },
];

export function escapeHtml(str) {
  return String(str)
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;');
}

export function renderBrandSvg(size = 34) {
  return `<svg width="${size}" height="${size}" viewBox="0 0 64 64" fill="none">
            <path class="brand-mark-apron" fill-rule="evenodd" clip-rule="evenodd" d="M18 6H23.5L32 20.5L40.5 6H46V21.5C46 28.5 50.5 33 56.5 33H59V58H54V38H49V58H15V38H10V58H5V33H7.5C13.5 33 18 28.5 18 21.5V6ZM22.5 14V22H27.2L22.5 14ZM41.5 14L36.8 22H41.5V14Z"/>
            <rect class="brand-mark-pocket" x="23.5" y="38.5" width="17" height="4.5" rx="0.5"/>
          </svg>`;
}

export function renderCheckIcon(size = 17) {
  return `<svg width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" aria-hidden="true"><path d="M20 6 9 17l-5-5"/></svg>`;
}

export function renderHead({
  title,
  description,
  canonicalPath,
  ogImage = `${SITE_CONFIG.urls.site}/assets/og-mandil.png`,
  ogImageAlt = 'Mandil — Software gastronómico para Argentina',
  jsonLd = null,
  robots = 'index, follow, max-image-preview:large, max-snippet:-1',
}) {
  const canonicalUrl = `${SITE_CONFIG.urls.site}${canonicalPath}`;
  const jsonLdTag = jsonLd
    ? `\n  <script type="application/ld+json">\n${JSON.stringify(jsonLd, null, 2)
        .split('\n')
        .map((line) => `    ${line}`)
        .join('\n')}\n  </script>`
    : '';

  return `<head>
  <meta charset="UTF-8">
  <meta name="viewport" content="width=device-width, initial-scale=1.0">
  <title>${escapeHtml(title)}</title>
  <meta name="description" content="${escapeHtml(description)}">
  <meta name="robots" content="${escapeHtml(robots)}">
  <link rel="canonical" href="${canonicalUrl}">
  <link rel="alternate" hreflang="es-AR" href="${canonicalUrl}">
  <link rel="alternate" hreflang="x-default" href="${canonicalUrl}">
  <link rel="icon" type="image/svg+xml" href="/assets/mandil-mark.svg">
  <meta name="color-scheme" content="light">
  <meta name="theme-color" content="#f3f1ec">
  <meta property="og:type" content="website">
  <meta property="og:site_name" content="${SITE_CONFIG.brand.name}">
  <meta property="og:locale" content="es_AR">
  <meta property="og:url" content="${canonicalUrl}">
  <meta property="og:title" content="${escapeHtml(title)}">
  <meta property="og:description" content="${escapeHtml(description)}">
  <meta property="og:image" content="${ogImage}">
  <meta property="og:image:alt" content="${escapeHtml(ogImageAlt)}">
  <meta name="twitter:card" content="summary_large_image">
  <meta name="twitter:title" content="${escapeHtml(title)}">
  <meta name="twitter:description" content="${escapeHtml(description)}">
  <meta name="twitter:image" content="${ogImage}">${jsonLdTag}
  <link rel="preconnect" href="https://fonts.googleapis.com">
  <link rel="preconnect" href="https://fonts.gstatic.com" crossorigin>
  <link href="https://fonts.googleapis.com/css2?family=Inter:wght@400;500;600;700&family=Space+Grotesk:wght@600;700&display=swap" rel="stylesheet">
  <link rel="stylesheet" href="/styles/tokens.css">
  <link rel="stylesheet" href="/styles/base.css">
  <link rel="stylesheet" href="/styles/components.css">
  <link rel="stylesheet" href="/styles/sections.css">
  <script type="module" src="/scripts/main.js"></script>
</head>`;
}

/**
 * Single shared header & navigation component used verbatim across all pages.
 */
export function renderHeader({ isHome = false, activeNavId = null, defaultPlan = SITE_CONFIG.plans.recetas.planValue } = {}) {
  const prefix = isHome ? '#' : '/#';
  const navLinks = NAV_ITEMS.map((item) => {
    const currentAttr = activeNavId === item.id ? ' aria-current="page"' : '';
    return `          <li><a href="${prefix}${item.id}"${currentAttr}>${item.label}</a></li>`;
  }).join('\n');

  return `  <header class="site-header" id="site-header">
    <div class="container header-inner">
      <a class="site-logo" href="/" aria-label="Mandil, volver al inicio"${isHome ? ' aria-current="page"' : ''}>
        <span class="brand-mark" aria-hidden="true">
          ${renderBrandSvg(34)}
        </span>
        <span>${SITE_CONFIG.brand.name}</span>
      </a>

      <nav class="site-nav" aria-label="Navegación principal">
        <button
          class="menu-button"
          type="button"
          popovertarget="site-menu"
          popovertargetaction="toggle"
          aria-controls="site-menu"
        >
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" aria-hidden="true">
            <path d="M4 7h16M4 12h16M4 17h16"/>
          </svg>
          <span>Menú</span>
        </button>

        <ul id="site-menu" class="site-menu" popover="auto">
${navLinks}
          <li class="nav-cta-item">
            <a
              class="btn btn--secondary btn--sm"
              href="${SITE_CONFIG.urls.demo}"
              target="_blank"
              rel="noopener noreferrer"
            >
              ${SITE_CONFIG.cta.demoLabel}
            </a>
            <button
              type="button"
              class="btn btn--primary btn--sm"
              command="show-modal"
              commandfor="access-modal"
              data-open-modal="access-modal"
              data-plan="${escapeHtml(defaultPlan)}"
            >
              ${SITE_CONFIG.cta.trialLabel}
            </button>
          </li>
        </ul>
      </nav>
    </div>
  </header>`;
}

/**
 * Renders the optional legal-entity block ONLY when at least one real value exists in SITE_CONFIG.legal.
 */
export function renderLegalIdentityLines() {
  const { razonSocial, cuit, domicilio } = SITE_CONFIG.legal;
  const lines = [];
  if (razonSocial) {
    lines.push(`<span>Responsable / Razón social: ${escapeHtml(razonSocial)}</span>`);
  }
  const secondLine = [cuit ? `CUIT: ${escapeHtml(cuit)}` : '', domicilio ? escapeHtml(domicilio) : '']
    .filter(Boolean)
    .join(' · ');
  if (secondLine) {
    lines.push(`<span>${secondLine}</span>`);
  }
  if (!lines.length) return '';
  return `\n          <div class="footer-legal-meta">\n            ${lines.join('\n            ')}\n          </div>`;
}

/**
 * Renders optional WhatsApp list item ONLY when SITE_CONFIG.legal.whatsapp is populated.
 */
export function renderWhatsAppListItem() {
  const { whatsapp, whatsappDisplay } = SITE_CONFIG.legal;
  if (!whatsapp) return '';
  const digits = whatsapp.replace(/\D/g, '');
  const label = whatsappDisplay || whatsapp;
  return `\n            <li><a href="https://wa.me/${digits}" target="_blank" rel="noopener noreferrer">WhatsApp: ${escapeHtml(label)}</a></li>`;
}

/**
 * Single shared footer across EVERY page (home, rubros, contacto, legales, baja).
 * Always includes visible "Dar de baja" link (/baja/) and omits empty legal/WhatsApp fields.
 */
export function renderFooter({ isHome = false } = {}) {
  const prefix = isHome ? '#' : '/#';
  const rubroLinks = RUBROS.map(
    (r) => `            <li><a href="/rubros/${r.slug}/">${escapeHtml(r.shortName)}</a></li>`
  ).join('\n');

  return `  <footer class="site-footer">
    <div class="container">
      <div class="footer-grid">
        <div class="footer-brand">
          <a class="footer-brand-row" href="/">
            <span class="brand-mark" style="inline-size:1.85rem;block-size:1.85rem;" aria-hidden="true">
              ${renderBrandSvg(28)}
            </span>
            <span>${SITE_CONFIG.brand.name}</span>
          </a>
          <p>${SITE_CONFIG.brand.slogan} Software gastronómico hecho en Argentina para locales independientes.</p>${renderLegalIdentityLines()}
        </div>

        <div class="footer-col">
          <h2>Producto</h2>
          <ul>
            <li><a href="${prefix}recetas">Recetas y costos</a></li>
            <li><a href="${prefix}producto">El sistema</a></li>
            <li><a href="${prefix}planes">Planes y precios</a></li>
            <li><a href="${prefix}preguntas">Preguntas frecuentes</a></li>
            <li><a href="${SITE_CONFIG.urls.demo}" target="_blank" rel="noopener noreferrer">${SITE_CONFIG.cta.demoLabel}</a></li>
          </ul>
        </div>

        <div class="footer-col">
          <h2>Por rubro</h2>
          <ul>
${rubroLinks}
          </ul>
        </div>

        <div class="footer-col">
          <h2>Contacto y legales</h2>
          <ul>
            <li><a href="mailto:${SITE_CONFIG.contact.email}">${SITE_CONFIG.contact.email}</a></li>${renderWhatsAppListItem()}
            <li><a href="/contacto/">Contacto y soporte</a></li>
            <li><a href="/baja/">Dar de baja</a></li>
            <li><a href="/terminos/">Términos y condiciones</a></li>
            <li><a href="/privacidad/">Política de privacidad (Ley 25.326)</a></li>
          </ul>
        </div>
      </div>

      <div class="footer-bottom">
        <span>© ${SITE_CONFIG.brand.year} ${SITE_CONFIG.brand.name} Argentina. Todos los derechos reservados.</span>
        <span>Tratamiento de datos personales conforme a la Ley 25.326 (República Argentina).</span>
      </div>
    </div>
  </footer>`;
}

/**
 * Every crop is shown at the same fraction of its 1x size (widths[0]), so app UI
 * text reads slightly smaller than page copy and all screenshots share one scale
 * regardless of the column they sit in.
 */
const CROP_DISPLAY_SCALE = 0.8;

/**
 * Shared responsive <picture> + accessible lightbox trigger for readable crops.
 * `widths` lists the crop files from 1x to 2x; widths[0] is the 1x CSS width.
 */
export function renderZoomableCropPicture({
  cropBase,
  widths,
  width,
  height,
  alt,
  fullBase,
  fullTitle,
  isLcp = false,
}) {
  const displayWidth = Math.round(widths[0] * CROP_DISPLAY_SCALE);
  // Below displayWidth plus page gutters the crop fills the column instead.
  const sizes = `(min-width: ${Math.ceil(displayWidth / 16) + 3}rem) ${displayWidth}px, calc(100vw - 3rem)`;
  const avifSrcset = widths.map((w) => `${cropBase}-${w}w.avif ${w}w`).join(', ');
  const webpSrcset = widths.map((w) => `${cropBase}-${w}w.webp ${w}w`).join(', ');
  const fallbackSrc = `${cropBase}-${widths[widths.length - 1]}w.webp`;
  const priorityAttrs = isLcp ? 'fetchpriority="high" decoding="async"' : 'loading="lazy" decoding="async"';

  return `<button
              type="button"
              class="screen-zoom-trigger"
              style="--crop-display-max: ${displayWidth}px;"
              data-open-lightbox
              data-lightbox-avif="${fullBase}.avif"
              data-lightbox-webp="${fullBase}.webp"
              data-lightbox-title="${escapeHtml(fullTitle)}"
              data-lightbox-alt="${escapeHtml(alt)}"
              aria-label="Ampliar captura completa: ${escapeHtml(fullTitle)}"
            >
              <picture>
                <source type="image/avif" srcset="${avifSrcset}" sizes="${sizes}">
                <source type="image/webp" srcset="${webpSrcset}" sizes="${sizes}">
                <img
                  src="${fallbackSrc}"
                  alt="${escapeHtml(alt)}"
                  width="${width}"
                  height="${height}"
                  ${priorityAttrs}
                >
              </picture>
              <span class="screen-zoom-pill" aria-hidden="true">
                <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><circle cx="11" cy="11" r="7"/><path d="m21 21-4.35-4.35"/><path d="M11 8v6M8 11h6"/></svg>
                Ver pantalla completa
              </span>
            </button>`;
}

/**
 * Single shared assisted-onboarding modal dialog across EVERY page.
 */
export function renderTrialModal({ defaultPlan = SITE_CONFIG.plans.recetas.planValue } = {}) {
  return `  <!-- ===== Native Modal Dialog for Assisted 30-Day Trial Request ===== -->
  <dialog id="access-modal" class="modal" closedby="any" aria-labelledby="modal-title">
    <div class="modal-header">
      <div>
        <h1 id="modal-title" class="modal-title">${SITE_CONFIG.cta.trialLabel}</h1>
        <p class="modal-subtitle">
          Alta asistida sin tarjeta · Plan seleccionado: <strong id="modal-plan-summary">${escapeHtml(defaultPlan)}</strong>
        </p>
      </div>
      <form method="dialog">
        <button type="submit" value="close" class="modal-close" aria-label="Cerrar ventana">
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" aria-hidden="true">
            <path d="M18 6 6 18M6 6l12 12"/>
          </svg>
        </button>
      </form>
    </div>

    <div class="modal-body">
      <form
        id="early-access-form"
        action="${SITE_CONFIG.urls.web3formsEndpoint}"
        method="POST"
        class="form-grid"
        novalidate
      >
        <input type="hidden" name="access_key" value="${SITE_CONFIG.urls.web3formsKey}">
        <input type="hidden" name="from_name" value="Mandil — Web Comercial">
        <input type="hidden" name="subject" value="Alta asistida — Mandil">
        <input type="hidden" id="lead-plan" name="plan" value="${escapeHtml(defaultPlan)}">
        <input type="checkbox" name="botcheck" tabindex="-1" autocomplete="off" aria-hidden="true" hidden>

        <ol class="modal-steps">
          <li><strong>1.</strong> Completás estos 3 datos en menos de 30 segundos.</li>
          <li><strong>2.</strong> Creamos tu espacio y te enviamos tus credenciales en <strong>${SITE_CONFIG.contact.activationSla}</strong> desde <code>${SITE_CONFIG.contact.email}</code>.</li>
          <li><strong>3.</strong> Entrás a cargar tus recetas y costos gratis por 30 días, sin poner tarjeta.</li>
        </ol>

        <div class="field">
          <label for="lead-name">Tu nombre <span aria-hidden="true">*</span></label>
          <input
            id="lead-name"
            name="name"
            type="text"
            class="input"
            required
            minlength="2"
            autocomplete="name"
            enterkeyhint="next"
            autofocus
            data-error="lead-name-error"
            placeholder="Ej.: Sofía Gómez"
          >
          <div id="lead-name-error" class="error-msg">
            <span role="img" aria-label="Error">!</span> Ingresá tu nombre (mínimo 2 letras).
          </div>
        </div>

        <div class="field">
          <label for="lead-email">Correo electrónico <span aria-hidden="true">*</span></label>
          <span id="lead-email-hint" class="field-hint">Ahí te enviamos el acceso a tu cuenta.</span>
          <input
            id="lead-email"
            name="email"
            type="email"
            class="input"
            required
            autocomplete="email"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            enterkeyhint="next"
            aria-describedby="lead-email-hint"
            data-error="lead-email-error"
            placeholder="sofia@tulocal.com"
          >
          <div id="lead-email-error" class="error-msg">
            <span role="img" aria-label="Error">!</span> Ingresá un correo válido.
          </div>
        </div>

        <div class="field">
          <label for="lead-business">Nombre de tu local o emprendimiento <span aria-hidden="true">*</span></label>
          <input
            id="lead-business"
            name="business"
            type="text"
            class="input"
            required
            minlength="2"
            autocomplete="organization"
            enterkeyhint="done"
            data-error="lead-business-error"
            placeholder="Ej.: Rotisería del Barrio"
          >
          <div id="lead-business-error" class="error-msg">
            <span role="img" aria-label="Error">!</span> Ingresá el nombre de tu local.
          </div>
        </div>

        <div id="early-access-error" class="form-error-banner" role="alert" hidden></div>

        <div style="display:flex;justify-content:flex-end;gap:0.75rem;flex-wrap:wrap;padding-block-start:0.25rem;">
          <button type="button" class="btn btn--ghost" data-close-modal="access-modal">Cancelar</button>
          <button type="submit" id="early-access-submit" class="btn btn--primary">${SITE_CONFIG.cta.modalSubmitLabel}</button>
        </div>

        <p class="modal-legal-note">
          Al enviar aceptás nuestros <a href="/terminos/">Términos y condiciones</a> y la <a href="/privacidad/">Política de privacidad (Ley 25.326)</a>.
        </p>
      </form>

      <div id="early-access-success" class="form-success" hidden tabindex="-1">
        <h2>¡Recibimos tu pedido!</h2>
        <p id="early-access-success-text">
          En ${SITE_CONFIG.contact.activationSla} te enviamos tus credenciales desde ${SITE_CONFIG.contact.email}.
        </p>
        <div style="display:flex;flex-wrap:wrap;gap:0.6rem;">
          <a
            class="btn btn--primary btn--sm"
            href="${SITE_CONFIG.urls.demo}"
            target="_blank"
            rel="noopener noreferrer"
          >
            Abrir demo mientras tanto
          </a>
          <button type="button" class="btn btn--secondary btn--sm" data-close-modal="access-modal">
            Cerrar
          </button>
        </div>
      </div>
    </div>
  </dialog>`;
}

/**
 * Accessible native <dialog> lightbox for full-screen product screenshots (zero external dependencies).
 */
export function renderLightboxDialog() {
  return `  <!-- ===== Accessible Native Lightbox Dialog ===== -->
  <dialog id="lightbox-modal" class="lightbox-dialog" closedby="any" aria-labelledby="lightbox-title">
    <div class="lightbox-header">
      <h1 id="lightbox-title" class="lightbox-title">Vista completa</h1>
      <form method="dialog">
        <button type="submit" value="close" class="modal-close" aria-label="Cerrar imagen ampliada" autofocus>
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" aria-hidden="true">
            <path d="M18 6 6 18M6 6l12 12"/>
          </svg>
        </button>
      </form>
    </div>
    <div class="lightbox-body">
      <picture>
        <source id="lightbox-source-avif" type="image/avif" srcset="">
        <img id="lightbox-img" src="" alt="" width="1280" height="800">
      </picture>
    </div>
  </dialog>`;
}
