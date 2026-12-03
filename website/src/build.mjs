import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { SITE_CONFIG } from './site.config.mjs';
import { formatARS, formatARSHtml } from './format.mjs';
import { RUBROS } from './rubros.data.mjs';
import {
  escapeHtml,
  renderCheckIcon,
  renderHead,
  renderHeader,
  renderFooter,
  renderZoomableCropPicture,
  renderTrialModal,
  renderLightboxDialog,
  NAV_ITEMS,
} from './components.mjs';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const WEBSITE_ROOT = path.resolve(__dirname, '..');
const { plans, cta, contact, urls, legal, brand, billing } = SITE_CONFIG;

const HOME_FAQS = [
  {
    q: '¿Cómo se cancela la suscripción?',
    aHtml: `No tenés contrato de permanencia ni penalidades. Podés pedir la baja sin iniciar sesión desde <a href="/baja/">el formulario de baja</a> o escribiendo a <a href="mailto:${contact.email}">${contact.email}</a> antes de tu próxima fecha de renovación y no se vuelve a cobrar el mes siguiente. Si elegiste pago anual, mantenés el acceso completo hasta terminar el período ya abonado.`,
    aText: `No tenés contrato de permanencia ni penalidades. Podés pedir la baja sin iniciar sesión desde https://mandilapp.com/baja/ o escribiendo a ${contact.email} antes de tu próxima fecha de renovación y no se vuelve a cobrar el mes siguiente. Si elegiste pago anual, mantenés el acceso completo hasta terminar el período ya abonado.`,
  },
  {
    q: '¿Cómo migro desde otro sistema o desde Excel con mi historial?',
    aHtml:
      'Importás tus listas de insumos, productos y precios desde un archivo CSV (lo guardás directo desde Excel). Durante la activación asistida te ayudamos a dejar cargados tus ingredientes y recetas base. Los comprobantes históricos del sistema anterior conviene conservarlos exportados como respaldo fiscal, y en Mandil arrancás con stock y saldos iniciales limpios desde el día uno.',
    aText:
      'Importás tus listas de insumos, productos y precios desde un archivo CSV (lo guardás directo desde Excel). Durante la activación asistida te ayudamos a dejar cargados tus ingredientes y recetas base. Los comprobantes históricos del sistema anterior conviene conservarlos exportados como respaldo fiscal, y en Mandil arrancás con stock y saldos iniciales limpios desde el día uno.',
  },
  {
    q: '¿Cómo se configura la facturación electrónica de ARCA?',
    aHtml:
      'La facturación electrónica ARCA está incluida desde el plan <strong>Local en Marcha</strong>. Te guiamos paso a paso: con tu clave fiscal en el portal de ARCA delegás el servicio de factura electrónica a Mandil y creás un punto de venta para web services; después cargás tu CUIT y ese punto de venta en la configuración del negocio. Funciona tanto para Monotributo (Factura C) como para Responsable Inscripto (Factura A y B).',
    aText:
      'La facturación electrónica ARCA está incluida desde el plan Local en Marcha. Te guiamos paso a paso: con tu clave fiscal en el portal de ARCA delegás el servicio de factura electrónica a Mandil y creás un punto de venta para web services; después cargás tu CUIT y ese punto de venta en la configuración del negocio. Funciona tanto para Monotributo (Factura C) como para Responsable Inscripto (Factura A y B).',
  },
  {
    q: '¿Qué impresoras funcionan con Mandil?',
    aHtml:
      'Funciona con cualquier impresora térmica de tickets o comandas de 58 mm u 80 mm (USB, red LAN o Bluetooth) con driver instalado en tu computadora o tablet, además de impresoras A4 comunes para remitos o reportes. No requiere marcas propietarias ni controladores fiscales homologados, porque la factura electrónica se emite online mediante ARCA.',
    aText:
      'Funciona con cualquier impresora térmica de tickets o comandas de 58 mm u 80 mm (USB, red LAN o Bluetooth) con driver instalado en tu computadora o tablet, además de impresoras A4 comunes para remitos o reportes. No requiere marcas propietarias ni controladores fiscales homologados, porque la factura electrónica se emite online mediante ARCA.',
  },
  {
    q: '¿Qué soporte tengo si necesito ayuda?',
    aHtml: `Tenés soporte humano directo desde Argentina por correo en <a href="mailto:${contact.email}">${contact.email}</a> de ${contact.supportHours}. Te acompañamos en la puesta en marcha inicial, la carga de tus primeras recetas y la configuración fiscal de ARCA.`,
    aText: `Tenés soporte humano directo desde Argentina por correo en ${contact.email} de ${contact.supportHours}. Te acompañamos en la puesta en marcha inicial, la carga de tus primeras recetas y la configuración fiscal de ARCA.`,
  },
  {
    q: '¿Qué pasa con mis datos si decido irme?',
    aHtml:
      'Tus datos son tuyos. Antes de cerrar tu cuenta podés pedirnos por correo una copia de tus productos, insumos, recetas, clientes y comprobantes en formato CSV. Una vez confirmada la baja, conservamos únicamente los respaldos mínimos durante el plazo legal y eliminamos tu información a pedido conforme a nuestra <a href="/privacidad/">Política de Privacidad (Ley 25.326)</a>.',
    aText:
      'Tus datos son tuyos. Antes de cerrar tu cuenta podés pedirnos por correo una copia de tus productos, insumos, recetas, clientes y comprobantes en formato CSV. Una vez confirmada la baja, conservamos únicamente los respaldos mínimos durante el plazo legal y eliminamos tu información a pedido conforme a nuestra Política de Privacidad (Ley 25.326).',
  },
];

function renderLegalBannerForLegalPage() {
  const parts = [];
  if (legal.razonSocial) parts.push(`Titular / Razón social: <strong>${escapeHtml(legal.razonSocial)}</strong>`);
  if (legal.cuit) parts.push(`CUIT: <strong>${escapeHtml(legal.cuit)}</strong>`);
  if (legal.domicilio) parts.push(`Domicilio: <strong>${escapeHtml(legal.domicilio)}</strong>`);
  if (!parts.length) return '';
  return `
          <div class="legal-entity-box">
            <p>${parts.join(' · ')} · Contacto oficial: <a href="mailto:${contact.email}">${contact.email}</a>.</p>
          </div>`;
}

function buildHomePage() {
  const jsonLd = {
    '@context': 'https://schema.org',
    '@graph': [
      {
        '@type': 'Organization',
        '@id': `${urls.site}/#organization`,
        name: brand.name,
        alternateName: 'Mandil Argentina',
        url: `${urls.site}/`,
        logo: `${urls.site}/assets/mandil-mark.svg`,
        email: contact.email,
        slogan: brand.slogan,
        areaServed: { '@type': 'Country', name: brand.country },
      },
      {
        '@type': 'WebSite',
        '@id': `${urls.site}/#website`,
        name: brand.name,
        url: `${urls.site}/`,
        inLanguage: 'es-AR',
        publisher: { '@id': `${urls.site}/#organization` },
      },
      {
        '@type': 'SoftwareApplication',
        '@id': `${urls.site}/#software`,
        name: brand.name,
        url: `${urls.site}/`,
        image: `${urls.site}/assets/og-mandil.png`,
        inLanguage: 'es-AR',
        applicationCategory: 'BusinessApplication',
        applicationSubCategory: 'Recipe Costing, Inventory & Restaurant Point of Sale Software',
        operatingSystem: 'Web, Android, iOS, Windows, macOS',
        description:
          'Software gastronómico desarrollado en Argentina para emprendedores independientes: recetas estandarizadas con costo vivo y alertas por suba de insumos (30 días gratis), punto de venta offline, arqueo de caja, stock automático y facturación electrónica ARCA incluida desde el plan Local en Marcha.',
        publisher: { '@id': `${urls.site}/#organization` },
        areaServed: { '@type': 'Country', name: brand.country },
        offers: [
          {
            '@type': 'Offer',
            name: plans.recetas.name,
            description: `30 días gratis la primera vez sin tarjeta. Luego ${formatARS(plans.recetas.monthly)}/mes (${formatARS(plans.recetas.annualMonthly)}/mes en pago anual de ${formatARS(plans.recetas.annualTotal)}).`,
            price: String(plans.recetas.monthly),
            priceCurrency: 'ARS',
            availability: 'https://schema.org/InStock',
            url: `${urls.site}/#planes`,
          },
          {
            '@type': 'Offer',
            name: plans.local.name,
            description: `POS offline, stock automático, arqueo de caja y facturación electrónica ARCA incluida. ${formatARS(plans.local.monthly)}/mes (${formatARS(plans.local.annualMonthly)}/mes en pago anual de ${formatARS(plans.local.annualTotal)}).`,
            price: String(plans.local.monthly),
            priceCurrency: 'ARS',
            availability: 'https://schema.org/InStock',
            url: `${urls.site}/#planes`,
          },
          {
            '@type': 'Offer',
            name: plans.salon.name,
            description: `Todo Local en Marcha más mesas con celular para mozos, comandas de cocina y producción por lotes. ${formatARS(plans.salon.monthly)}/mes (${formatARS(plans.salon.annualMonthly)}/mes en pago anual de ${formatARS(plans.salon.annualTotal)}).`,
            price: String(plans.salon.monthly),
            priceCurrency: 'ARS',
            availability: 'https://schema.org/InStock',
            url: `${urls.site}/#planes`,
          },
        ],
      },
      {
        '@type': 'FAQPage',
        '@id': `${urls.site}/#faq`,
        mainEntity: HOME_FAQS.map((f) => ({
          '@type': 'Question',
          name: f.q,
          acceptedAnswer: { '@type': 'Answer', text: f.aText },
        })),
      },
    ],
  };

  const head = renderHead({
    title: 'Mandil — Sabé si cada plato te deja plata | Recetas, costos y POS gastronómico',
    description:
      'Cargás tus insumos y recetas y ves el costo real por porción. 30 días gratis sin tarjeta en Recetas y Costos, y escalá a caja offline, stock automático y ARCA cuando quieras.',
    canonicalPath: '/',
    ogImageAlt: 'Captura de Recetas y costos en Mandil mostrando ingredientes, costo por porción y precio de venta',
    jsonLd,
  });

  const heroCrop = renderZoomableCropPicture({
    cropBase: '/assets/crop-receta',
    widths: [480, 960],
    width: 960,
    height: 840,
    alt: 'Recorte legible de la receta Café con leche en Mandil con costo por porción, ingredientes y precio de venta',
    fullBase: '/assets/screen-recetas',
    fullTitle: 'Recetas y costos — Pantalla completa',
    isLcp: true,
  });

  const posCrop = renderZoomableCropPicture({
    cropBase: '/assets/crop-pos',
    widths: [400, 800],
    width: 800,
    height: 1200,
    alt: 'Recorte legible del carrito del Punto de Venta de Mandil con productos, observaciones y botón Cobrar',
    fullBase: '/assets/screen-pos',
    fullTitle: 'Punto de Venta (POS) — Pantalla completa',
    isLcp: false,
  });

  const arqueoCrop = renderZoomableCropPicture({
    cropBase: '/assets/crop-arqueo',
    widths: [520, 1040],
    width: 1040,
    height: 900,
    alt: 'Recorte legible del arqueo de caja en Mandil con conteo por denominación de billetes argentinos y diferencia',
    fullBase: '/assets/screen-arqueo',
    fullTitle: 'Caja diaria y arqueo por billetes — Pantalla completa',
    isLcp: false,
  });

  return `<!DOCTYPE html>
<html lang="es-AR">
${head}
<body>
  <a class="skip-link" href="#contenido-principal">Saltar al contenido principal</a>

${renderHeader({ isHome: true })}

  <main id="contenido-principal">
    <!-- ===== 1. Hero Aligned Strictly to Recetas y Costos ===== -->
    <section class="hero-wrap" id="inicio" aria-labelledby="hero-heading">
      <div class="container hero-split">
        <div class="hero-copy">
          <span class="hero-kicker">${brand.slogan}</span>

          <h1 id="hero-heading" class="hero-title">
            Sabé si cada plato te
            <span class="hero-accent-word">deja plata</span>
          </h1>

          <p class="hero-lead">
            Cargás tus insumos y recetas y ves el costo real por porción. 30 días gratis, sin tarjeta.
          </p>

          <form id="hero-email-form" class="hero-pill-form" novalidate aria-label="${cta.trialLabel} por correo">
            <label for="hero-email-input" class="visually-hidden">Tu correo electrónico</label>
            <input
              id="hero-email-input"
              name="email"
              type="email"
              class="hero-pill-input"
              required
              autocomplete="email"
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              enterkeyhint="next"
              placeholder="Tu correo electrónico*"
              aria-describedby="hero-email-error"
            >
            <button type="submit" class="btn btn--primary hero-pill-btn">
              ${cta.trialLabel}
            </button>
          </form>
          <div id="hero-email-error" class="hero-pill-error" role="status" aria-live="polite" hidden>
            Ingresá un correo válido (ej.: nombre@gmail.com).
          </div>

          <div class="hero-reassurance">
            <span>Sin tarjeta · Alta asistida en ${contact.activationSla}</span>
            <a href="#planes">
              Desde ${formatARSHtml(plans.recetas.monthly)} / mes
              <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
                <path d="M5 12h14"/>
                <path d="m12 5 7 7-7 7"/>
              </svg>
            </a>
          </div>
        </div>

        <div class="hero-media">
          <figure class="screen-frame" style="margin:0;">
            <div class="screen-frame-bar" aria-hidden="true">
              <span class="screen-frame-dots"><span></span><span></span><span></span></span>
              <span class="screen-frame-title">Mandil · Recetas y costos</span>
              <span class="badge badge--brand">30 días gratis</span>
            </div>
            ${heroCrop}
            <figcaption class="screen-frame-foot">
              <div class="screen-frame-metrics">
                <div class="screen-frame-metric">
                  <span>Receta: Café con leche</span>
                  <strong class="tnum">${formatARS(1033)} costo · ${formatARS(4200)} venta</strong>
                </div>
                <div class="screen-frame-metric">
                  <span>Margen bruto</span>
                  <strong class="tnum is-ok">75,4 %</strong>
                </div>
              </div>
              <a
                class="btn btn--secondary btn--sm"
                href="${urls.demo}"
                target="_blank"
                rel="noopener noreferrer"
              >
                Abrir demo
              </a>
            </figcaption>
          </figure>
        </div>
      </div>
    </section>

    <!-- ===== Clickable Verticals Strip (SEO Rubro Links) ===== -->
    <nav class="rubros-strip" aria-label="Soluciones por rubro gastronómico">
      <div class="container">
        <ul class="rubros-list">
          ${RUBROS.map((r) => `<li><a href="/rubros/${r.slug}/">${escapeHtml(r.shortName)}</a></li>`).join('\n          ')}
        </ul>
      </div>
    </nav>

    <!-- ===== 2. Interactive Margin Simulator + 3 Recetas y Costos Pillars ===== -->
    <section class="section" id="recetas" aria-labelledby="recetas-heading">
      <div class="container">
        <div class="section-head">
          <span class="section-kicker">Plan Recetas y Costos</span>
          <h2 id="recetas-heading" class="section-title">Subió un insumo. ¿Seguís ganando?</h2>
        </div>

        <div class="editorial-split">
          <ul class="hairline-features">
            <li>
              <span class="hairline-icon" aria-hidden="true">
                <svg width="19" height="19" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
                  <path d="M12 2v20M2 12h20"/>
                  <rect x="4" y="4" width="16" height="16" rx="2"/>
                </svg>
              </span>
              <div>
                <h3>Subrecetas, rendimientos y mermas</h3>
                <p>Armás salsas, masas o rellenos una sola vez y convertimos kg/gr o lt/ml automáticamente para calcular el costo real por porción.</p>
              </div>
            </li>

            <li>
              <span class="hairline-icon" aria-hidden="true">
                <svg width="19" height="19" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
                  <path d="M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z"/>
                  <path d="M14 2v6h6"/>
                  <path d="M9 15h6"/>
                </svg>
              </span>
              <div>
                <h3>Compras con facturas A, B y C</h3>
                <p>Cargás cada factura de proveedor con sus alícuotas e impuestos, y Mandil toma el costo neto o final según tu condición frente al IVA para que el costo de tus ingredientes se actualice al instante.</p>
              </div>
            </li>

            <li>
              <span class="hairline-icon" aria-hidden="true">
                <svg width="19" height="19" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
                  <path d="M3 3v18h18"/>
                  <path d="m19 9-5 5-4-4-3 3"/>
                </svg>
              </span>
              <div>
                <h3>Alertas de margen ante aumentos</h3>
                <p>Cuando sube un insumo ves al momento qué platos quedaron por debajo de tu margen objetivo para ajustar precios antes de perder plata.</p>
              </div>
            </li>
          </ul>

          <div class="sim-showcase reveal-on-scroll" aria-label="Simulador de aumento de insumos">
            <div class="sim-head">
              <h3>Simulá un aumento de proveedor</h3>
              <span class="badge badge--brand">Interactivo</span>
            </div>

            <div class="sim-panel">
              <div class="sim-control">
                <div class="sim-control-head">
                  <label for="cost-increase-slider">Aumento de insumos:</label>
                  <output id="cost-increase-output" class="sim-delta tnum" for="cost-increase-slider">+15 %</output>
                </div>
                <input
                  id="cost-increase-slider"
                  class="sim-range"
                  type="range"
                  min="0"
                  max="40"
                  step="5"
                  value="15"
                >
              </div>

              <div class="sim-results" id="sim-results" aria-live="polite">
                <div class="sim-row">
                  <strong>Café con leche</strong>
                  <div class="sim-row-meta tnum">
                    <span>Costo: ${formatARS(1188)} · Venta: ${formatARS(4200)}</span>
                    <span class="sim-pill sim-pill--ok">Margen 71,7 %</span>
                  </div>
                </div>
                <div class="sim-row">
                  <strong>Hamburguesa Clásica</strong>
                  <div class="sim-row-meta tnum">
                    <span>Costo: ${formatARS(9775)} · Venta: ${formatARS(13900)}</span>
                    <span class="sim-pill sim-pill--warn">Margen 29,7 % · Alerta</span>
                  </div>
                </div>
                <div class="sim-row">
                  <strong>Milanesa Napolitana con fritas</strong>
                  <div class="sim-row-meta tnum">
                    <span>Costo: ${formatARS(12650)} · Venta: ${formatARS(16500)}</span>
                    <span class="sim-pill sim-pill--danger">Margen 23,3 % · Crítico</span>
                  </div>
                </div>
              </div>

              <div class="sim-summary">
                <span id="sim-alert-text">2 platos quedaron debajo del 30 % de margen objetivo.</span>
                <button
                  type="button"
                  class="btn btn--primary btn--sm"
                  command="show-modal"
                  commandfor="access-modal"
                  data-open-modal="access-modal"
                  data-plan="${escapeHtml(plans.recetas.planValue)}"
                >
                  ${cta.trialLabel}
                </button>
              </div>
            </div>
          </div>
        </div>
      </div>
    </section>

    <!-- ===== 3. Real Product Readable Crops + Lightbox (#producto) ===== -->
    <section class="section section--alt" id="producto" aria-labelledby="producto-heading">
      <div class="container">
        <div class="section-head">
          <span class="section-kicker">El sistema por dentro</span>
          <h2 id="producto-heading" class="section-title">Así se ve Mandil en la operación real</h2>
          <p class="section-lead">
            Arrancás gratis ordenando tus recetas y costos. Cuando sumás caja y mostrador en <strong>Local en Marcha</strong>, usás las mismas recetas para cobrar offline, descontar stock, emitir factura electrónica <strong>ARCA incluida</strong> y cerrar tu caja sin Excel.
          </p>
        </div>

        <div class="product-tour-grid">
          <article class="screen-card">
            <div class="screen-card-head">
              <h3>Punto de venta con control de stock</h3>
              <span class="badge badge--ok">Local en Marcha · ARCA incluida</span>
            </div>
            <p>
              Cobrás rápido con efectivo, transferencia o tarjeta combinados, notas de cocina, factura ARCA desde caja y aviso automático cuando un plato queda con pocas porciones o sin stock.
            </p>
            <div class="screen-card-media screen-card-media--framed">
              ${posCrop}
            </div>
          </article>

          <article class="screen-card">
            <div class="screen-card-head">
              <h3>Caja diaria y arqueo por billetes</h3>
              <span class="badge badge--ok">Local en Marcha</span>
            </div>
            <p>
              Registrás gastos menores o retiros auditados y cerrás el turno contando billetes argentinos (${formatARS(20000)}, ${formatARS(10000)}, ${formatARS(2000)}, ${formatARS(1000)}) con detección instantánea de faltantes o sobrantes.
            </p>
            <div class="screen-card-media screen-card-media--framed">
              ${arqueoCrop}
            </div>
          </article>
        </div>

        <div class="tour-cta-bar">
          <div>
            <strong>¿Querés probar las pantallas antes de registrarte?</strong>
            <p>Abrí la demo interactiva en <code>demo.mandilapp.com</code> con un local de ejemplo ya cargado.</p>
          </div>
          <a
            class="btn btn--secondary"
            href="${urls.demo}"
            target="_blank"
            rel="noopener noreferrer"
          >
            Explorar demo interactiva
          </a>
        </div>
      </div>
    </section>

    <!-- ===== 4. Dedicated Rubro Pages Directory (#rubros) ===== -->
    <section class="section" id="rubros" aria-labelledby="rubros-heading">
      <div class="container">
        <div class="section-head">
          <span class="section-kicker">Tu rubro</span>
          <h2 id="rubros-heading" class="section-title">Pensado para cómo trabaja tu local</h2>
          <p class="section-lead">
            Corre en la computadora, tablet o celular que ya tenés, sin comprar equipamiento propietario. Elegí tu rubro para ver cómo te ayuda Mandil en el día a día.
          </p>
        </div>

        <div class="rubros-grid">
          ${RUBROS.map(
            (r) => `<a class="rubro-card" href="/rubros/${r.slug}/">
            <h3>${escapeHtml(r.cardTitle)}</h3>
            <p>${escapeHtml(r.cardSummary)}</p>
            <span class="rubro-card-link">${escapeHtml(r.cardCta)} →</span>
          </a>`
          ).join('\n          ')}
        </div>
      </div>
    </section>

    <!-- ===== 5. Clear, Transparent 3-Tier Pricing (#planes) ===== -->
    <section
      class="section section--soft"
      id="planes"
      data-commercial-slot="pricing-live"
      aria-labelledby="planes-heading"
    >
      <div class="container">
        <div class="pricing-toolbar">
          <div class="section-head" style="margin-block-end:0;">
            <span class="section-kicker">Planes y precios</span>
            <h2 id="planes-heading" class="section-title">
              Arrancá 30 días gratis y escalá cuando quieras
            </h2>
            <p class="pricing-meta-note">
              Todos los valores son <strong>precios finales en pesos argentinos (ARS)</strong>: Mandil emite ${billing.invoiceType} (${billing.taxRegime}), sin IVA discriminado. Precio de lanzamiento congelado por 12 meses.
            </p>
          </div>

          <div class="billing-switch" role="group" aria-label="Frecuencia de facturación">
            <button type="button" class="billing-btn" data-billing="monthly" aria-pressed="true">
              Mensual
            </button>
            <button type="button" class="billing-btn" data-billing="annual" aria-pressed="false">
              Anual <span class="billing-save">-20 %</span>
            </button>
          </div>
        </div>

        <div class="pricing-grid reveal-on-scroll">
          <!-- Tier 1 -->
          <article class="plan-card plan-card--featured">
            <div class="plan-head">
              <div class="plan-tag-row">
                <span class="badge badge--brand">${plans.recetas.trialTag}</span>
              </div>
              <h3 class="plan-name">${plans.recetas.name}</h3>
              <p class="plan-desc">${plans.recetas.description}</p>
            </div>

            <div class="plan-price-block">
              <div class="plan-price-row">
                <span class="plan-amount tnum nowrap" data-price-monthly="${formatARS(plans.recetas.monthly)}" data-price-annual="${formatARS(plans.recetas.annualMonthly)}">${formatARS(plans.recetas.monthly)}</span>
                <span class="plan-period">/ mes</span>
              </div>
              <span class="plan-trial-note">${plans.recetas.trialNote}</span>
              <span class="plan-annual-total tnum" data-annual-total hidden>
                <span>Total anual: ${formatARSHtml(plans.recetas.annualTotal)} / año</span>
                <span class="plan-annual-savings">Ahorrás ${formatARS(plans.recetas.annualSavings)}</span>
              </span>
              <span class="plan-billing-note" data-note-monthly="Facturación mensual · Cancelás cuando quieras" data-note-annual="Un solo pago anual · Ahorrás 20 % vs. mensual">
                Facturación mensual · Cancelás cuando quieras
              </span>
            </div>

            <ul class="plan-features">
              <li>${renderCheckIcon()}<span><strong>Recetas estandarizadas</strong> y subrecetas</span></li>
              <li>${renderCheckIcon()}<span>Conversión kg/gr, lt/ml y mermas</span></li>
              <li>${renderCheckIcon()}<span>Compras con facturas <strong>A, B y C</strong></span></li>
              <li>${renderCheckIcon()}<span>Alertas de margen ante aumento de insumos</span></li>
            </ul>

            <div class="plan-cta">
              <button
                type="button"
                class="btn btn--primary btn--lg"
                command="show-modal"
                commandfor="access-modal"
                data-open-modal="access-modal"
                data-plan="${escapeHtml(plans.recetas.planValue)}"
              >
                ${cta.trialLabel}
              </button>
            </div>
          </article>

          <!-- Tier 2 -->
          <article class="plan-card">
            <div class="plan-head">
              <div class="plan-tag-row">
                <span class="badge badge--ok">${plans.local.badge}</span>
              </div>
              <h3 class="plan-name">${plans.local.name}</h3>
              <p class="plan-desc">${plans.local.description}</p>
            </div>

            <div class="plan-price-block">
              <div class="plan-price-row">
                <span class="plan-amount tnum nowrap" data-price-monthly="${formatARS(plans.local.monthly)}" data-price-annual="${formatARS(plans.local.annualMonthly)}">${formatARS(plans.local.monthly)}</span>
                <span class="plan-period">/ mes</span>
              </div>
              <span class="plan-trial-note">${plans.local.trialNote}</span>
              <span class="plan-annual-total tnum" data-annual-total hidden>
                <span>Total anual: ${formatARSHtml(plans.local.annualTotal)} / año</span>
                <span class="plan-annual-savings">Ahorrás ${formatARS(plans.local.annualSavings)}</span>
              </span>
              <span class="plan-billing-note" data-note-monthly="Usuarios ilimitados · Facturación mensual" data-note-annual="Usuarios ilimitados · Un solo pago anual (-20 %)">
                Usuarios ilimitados · Facturación mensual
              </span>
            </div>

            <ul class="plan-features">
              <li>${renderCheckIcon()}<span><strong>Todo lo de Recetas y Costos +</strong></span></li>
              <li>${renderCheckIcon()}<span>POS rápido con <strong>cobro offline</strong></span></li>
              <li>${renderCheckIcon()}<span>Stock automático y arqueo de caja por billetes</span></li>
              <li>${renderCheckIcon()}<span><strong>Facturación electrónica ARCA incluida</strong> (Monotributo y RI)</span></li>
            </ul>

            <div class="plan-cta">
              <button
                type="button"
                class="btn btn--secondary btn--lg"
                command="show-modal"
                commandfor="access-modal"
                data-open-modal="access-modal"
                data-plan="${escapeHtml(plans.local.planValue)}"
              >
                Quiero este plan
              </button>
            </div>
          </article>

          <!-- Tier 3 -->
          <article class="plan-card">
            <div class="plan-head">
              <div class="plan-tag-row">
                <span class="badge badge--warn">${plans.salon.badge}</span>
              </div>
              <h3 class="plan-name">${plans.salon.name}</h3>
              <p class="plan-desc">${plans.salon.description}</p>
            </div>

            <div class="plan-price-block">
              <div class="plan-price-row">
                <span class="plan-amount tnum nowrap" data-price-monthly="${formatARS(plans.salon.monthly)}" data-price-annual="${formatARS(plans.salon.annualMonthly)}">${formatARS(plans.salon.monthly)}</span>
                <span class="plan-period">/ mes</span>
              </div>
              <span class="plan-trial-note">${plans.salon.trialNote}</span>
              <span class="plan-annual-total tnum" data-annual-total hidden>
                <span>Total anual: ${formatARSHtml(plans.salon.annualTotal)} / año</span>
                <span class="plan-annual-savings">Ahorrás ${formatARS(plans.salon.annualSavings)}</span>
              </span>
              <span class="plan-billing-note" data-note-monthly="Todos los módulos · Facturación mensual" data-note-annual="Todos los módulos · Un solo pago anual (-20 %)">
                Todos los módulos · Facturación mensual
              </span>
            </div>

            <ul class="plan-features">
              <li>${renderCheckIcon()}<span><strong>Todo Local en Marcha (incluye ARCA) +</strong></span></li>
              <li>${renderCheckIcon()}<span>Mesas y <strong>pedidos desde el celu del mozo</strong></span></li>
              <li>${renderCheckIcon()}<span>Comandas en pantalla (KDS) o impresora</span></li>
              <li>${renderCheckIcon()}<span><strong>Producción por lotes</strong> y panel móvil del dueño</span></li>
            </ul>

            <div class="plan-cta">
              <button
                type="button"
                class="btn btn--secondary btn--lg"
                command="show-modal"
                commandfor="access-modal"
                data-open-modal="access-modal"
                data-plan="${escapeHtml(plans.salon.planValue)}"
              >
                Quiero este plan
              </button>
            </div>
          </article>
        </div>

        <div class="pricing-policy-strip">
          <p>
            <strong>Sin permanencia ni multas de cancelación:</strong> podés dar de baja tu suscripción en cualquier momento desde <a href="/baja/">el formulario de baja</a> o escribiendo a <a href="mailto:${contact.email}">${contact.email}</a>. Si te vas, te enviamos una copia de tus recetas, insumos, productos y registros en CSV.
          </p>
        </div>

        <details class="accordion-item details-disclosure">
          <summary>Ver listado completo de funciones incluidas</summary>
          <div class="details-disclosure-grid">
            <div>
              <strong>Recetas, stock y compras</strong>
              <ul>
                <li>Subrecetas, rendimientos y mermas</li>
                <li>Conteo físico y libro de movimientos</li>
                <li>Proveedores, CUIT y compras A/B/C</li>
                <li>Pedido de compra sugerido</li>
              </ul>
            </div>
            <div>
              <strong>Caja y cobros (Local en Marcha+)</strong>
              <ul>
                <li>Pagos combinados y vueltos</li>
                <li>Factura electrónica ARCA y tickets</li>
                <li>Arqueo por billetes e historial</li>
                <li>Anulaciones y devoluciones auditadas</li>
              </ul>
            </div>
            <div>
              <strong>Salón, cocina y envíos (Salón+)</strong>
              <ul>
                <li>Plano simple de mesas y propinas</li>
                <li>Ingreso por PIN y revocación rápida</li>
                <li>Comandas por área (cocina/barra)</li>
                <li>Delivery propio y clientes frecuentes</li>
              </ul>
            </div>
            <div>
              <strong>Números del dueño</strong>
              <ul>
                <li>Aumento masivo de precios</li>
                <li>Margen neto por canal y comisión</li>
                <li>Gastos fijos y cierre diario móvil</li>
                <li>Importación inicial desde CSV (exportable desde Excel)</li>
              </ul>
            </div>
          </div>
        </details>
      </div>
    </section>

    <!-- ===== 6. Real Customer FAQ (#preguntas) ===== -->
    <section class="section" id="preguntas" aria-labelledby="faq-heading">
      <div class="container" style="max-inline-size:52rem;">
        <div class="section-head">
          <span class="section-kicker">Preguntas frecuentes</span>
          <h2 id="faq-heading" class="section-title">Respuestas claras antes de empezar</h2>
        </div>

        <div class="accordion">
          ${HOME_FAQS.map(
            (f) => `<details class="accordion-item">
            <summary>${escapeHtml(f.q)}</summary>
            <div class="accordion-body">
              <p>${f.aHtml}</p>
            </div>
          </details>`
          ).join('\n\n          ')}
        </div>
      </div>
    </section>
  </main>

${renderFooter({ isHome: true })}

${renderTrialModal()}

${renderLightboxDialog()}
</body>
</html>
`;
}

function buildRubroPage(r) {
  const otherRubros = RUBROS.filter((o) => o.slug !== r.slug);
  const canonicalPath = `/rubros/${r.slug}/`;
  const url = `${urls.site}${canonicalPath}`;

  const jsonLd = {
    '@context': 'https://schema.org',
    '@graph': [
      {
        '@type': 'BreadcrumbList',
        itemListElement: [
          { '@type': 'ListItem', position: 1, name: 'Inicio', item: `${urls.site}/` },
          { '@type': 'ListItem', position: 2, name: 'Tu rubro', item: `${urls.site}/#rubros` },
          { '@type': 'ListItem', position: 3, name: r.shortName, item: url },
        ],
      },
      {
        '@type': 'SoftwareApplication',
        name: `Mandil — ${r.h1}`,
        url,
        inLanguage: 'es-AR',
        applicationCategory: 'BusinessApplication',
        operatingSystem: 'Web, Android, iOS, Windows, macOS',
        description: r.description,
        areaServed: { '@type': 'Country', name: brand.country },
      },
      {
        '@type': 'FAQPage',
        mainEntity: r.faqs.map((f) => ({
          '@type': 'Question',
          name: f.q,
          acceptedAnswer: { '@type': 'Answer', text: f.a },
        })),
      },
    ],
  };

  const head = renderHead({
    title: r.title,
    description: r.description,
    canonicalPath,
    jsonLd,
  });

  let heroMediaHtml = '';
  if (r.heroMedia.type === 'image') {
    const m = r.heroMedia;
    heroMediaHtml = `<figure class="screen-frame" style="margin:0;">
              <div class="screen-frame-bar" aria-hidden="true">
                <span class="screen-frame-dots"><span></span><span></span><span></span></span>
                <span class="screen-frame-title">${escapeHtml(m.frameLabel)}</span>
                <span class="badge badge--brand">30 días gratis</span>
              </div>
              ${renderZoomableCropPicture({
                cropBase: m.cropBase,
                widths: m.widths,
                width: m.width,
                height: m.height,
                alt: m.alt,
                fullBase: m.fullBase,
                fullTitle: m.fullTitle,
                isLcp: true,
              })}
              <figcaption class="screen-frame-foot">
                <div class="screen-frame-metrics">
                  <div class="screen-frame-metric">
                    <span>${escapeHtml(m.metricLabel)}</span>
                    <strong class="tnum">${escapeHtml(m.metricValue)}</strong>
                  </div>
                </div>
                <span class="badge badge--ok">${escapeHtml(m.metricBadge)}</span>
              </figcaption>
            </figure>`;
  } else {
    const m = r.heroMedia;
    heroMediaHtml = `<div class="screen-frame rubro-placeholder-frame">
              <div class="screen-frame-bar" aria-hidden="true">
                <span class="screen-frame-dots"><span></span><span></span><span></span></span>
                <span class="screen-frame-title">${escapeHtml(m.frameLabel)}</span>
                <span class="badge badge--brand">${escapeHtml(m.badge)}</span>
              </div>
              <div class="rubro-placeholder-body">
                <div class="rubro-placeholder-head">
                  <span class="badge badge--warn">Ejemplo del rubro</span>
                  <h2>${escapeHtml(m.exampleTitle)}</h2>
                  <p>${escapeHtml(m.exampleSubtitle)}</p>
                </div>
                <ul class="rubro-placeholder-list">
                  ${m.items
                    .map(
                      (item) => `<li>
                    <strong>${escapeHtml(item.label)}</strong>
                    <span>${escapeHtml(item.detail)}</span>
                  </li>`
                    )
                    .join('\n                  ')}
                </ul>
              </div>
            </div>`;
  }

  return `<!DOCTYPE html>
<html lang="es-AR">
${head}
<body>
  <a class="skip-link" href="#contenido-principal">Saltar al contenido principal</a>

${renderHeader({ isHome: false, activeNavId: 'rubros', defaultPlan: r.recommendedPlan })}

  <main id="contenido-principal">
    <section class="hero-wrap">
      <div class="container">
        <nav aria-label="Ruta de navegación">
          <ol class="breadcrumb">
            <li><a href="/">Inicio</a></li>
            <li aria-hidden="true">/</li>
            <li><a href="/#rubros">Tu rubro</a></li>
            <li aria-hidden="true">/</li>
            <li aria-current="page">${escapeHtml(r.shortName)}</li>
          </ol>
        </nav>

        <div class="hero-split">
          <div class="hero-copy">
            <span class="hero-kicker">${escapeHtml(r.kicker)}</span>
            <h1 class="hero-title">${escapeHtml(r.h1)}</h1>
            <p class="hero-lead">${escapeHtml(r.lead)}</p>
            <div style="display:flex;flex-wrap:wrap;gap:0.75rem;">
              <button
                type="button"
                class="btn btn--primary btn--lg"
                command="show-modal"
                commandfor="access-modal"
                data-open-modal="access-modal"
                data-plan="${escapeHtml(r.recommendedPlan)}"
              >
                ${cta.trialLabel}
              </button>
              <a
                class="btn btn--secondary btn--lg"
                href="${urls.demo}"
                target="_blank"
                rel="noopener noreferrer"
              >
                ${cta.demoLabel}
              </a>
            </div>
            <div class="hero-reassurance">
              <span>Sin tarjeta · Alta asistida en ${contact.activationSla} · Desde ${formatARSHtml(plans.recetas.monthly)} / mes</span>
            </div>
          </div>

          <div class="hero-media">
            ${heroMediaHtml}
          </div>
        </div>
      </div>
    </section>

    <section class="section">
      <div class="container">
        <div class="section-head">
          <span class="section-kicker">Cómo te ayuda Mandil</span>
          <h2 class="section-title">Pensado para la operación diaria de ${escapeHtml(r.shortName.toLowerCase())}</h2>
        </div>

        <div class="rubro-benefits-grid">
          ${r.benefits
            .map(
              (b) => `<article class="benefit-box">
            <h3>${escapeHtml(b.title)}</h3>
            <p>${escapeHtml(b.body)}</p>
          </article>`
            )
            .join('\n          ')}
        </div>

        <div class="tour-cta-bar">
          <div>
            <strong>Planes transparentes: precios finales en pesos argentinos</strong>
            <p>
              <strong>${plans.recetas.name}</strong> (30 días gratis, luego ${formatARSHtml(plans.recetas.monthly)}/mes) · <strong>${plans.local.name}</strong> con POS offline y ARCA incluida (${formatARSHtml(plans.local.monthly)}/mes) · <strong>${plans.salon.name}</strong> (${formatARSHtml(plans.salon.monthly)}/mes). Cancelás cuando quieras.
            </p>
          </div>
          <a class="btn btn--secondary" href="/#planes">Comparar planes</a>
        </div>
      </div>
    </section>

    <section class="section section--soft" aria-labelledby="rubro-faq-heading">
      <div class="container" style="max-inline-size:52rem;">
        <div class="section-head">
          <span class="section-kicker">Preguntas frecuentes de ${escapeHtml(r.shortName.toLowerCase())}</span>
          <h2 id="rubro-faq-heading" class="section-title">Dudas puntuales del rubro</h2>
        </div>

        <div class="accordion">
          ${r.faqs
            .map(
              (f) => `<details class="accordion-item">
            <summary>${escapeHtml(f.q)}</summary>
            <div class="accordion-body">
              <p>${escapeHtml(f.a)}</p>
            </div>
          </details>`
            )
            .join('\n\n          ')}
        </div>
      </div>
    </section>

    <section class="section section--alt">
      <div class="container">
        <div class="section-head" style="margin-block-end:var(--space-5);">
          <span class="section-kicker">Otros rubros</span>
          <h2 class="section-title" style="font-size:var(--text-2xl);">También usamos Mandil en</h2>
        </div>
        <ul class="rubros-list" style="justify-content:flex-start;">
          ${otherRubros.map((o) => `<li><a href="/rubros/${o.slug}/">${escapeHtml(o.shortName)} →</a></li>`).join('\n          ')}
        </ul>
      </div>
    </section>
  </main>

${renderFooter({ isHome: false })}

${renderTrialModal({ defaultPlan: r.recommendedPlan })}

${r.heroMedia.type === 'image' ? renderLightboxDialog() : ''}
</body>
</html>
`;
}

function buildTerminosPage() {
  const jurisdiccionText = legal.jurisdiccion
    ? `los tribunales ordinarios competentes de ${escapeHtml(legal.jurisdiccion)}`
    : 'los tribunales ordinarios competentes de la República Argentina';

  const head = renderHead({
    title: 'Términos y condiciones — Mandil Argentina',
    description: `Términos y condiciones de uso de Mandil: prueba gratuita de 30 días en Recetas y Costos, planes en ARS con precio final, cancelación sin permanencia y propiedad de los datos.`,
    canonicalPath: '/terminos/',
    robots: 'index, follow',
  });

  return `<!DOCTYPE html>
<html lang="es-AR">
${head}
<body>
  <a class="skip-link" href="#contenido-principal">Saltar al contenido principal</a>

${renderHeader({ isHome: false })}

  <main id="contenido-principal">
    <section class="page-hero">
      <div class="container">
        <nav aria-label="Ruta de navegación">
          <ol class="breadcrumb">
            <li><a href="/">Inicio</a></li>
            <li aria-hidden="true">/</li>
            <li aria-current="page">Términos y condiciones</li>
          </ol>
        </nav>
        <h1 class="section-title">Términos y condiciones de uso</h1>
        <p class="section-lead" style="margin-block-start:var(--space-3);">
          Última actualización: ${brand.lastUpdatedLegal} · Aplicable a usuarios y clientes de Mandil en la República Argentina.
        </p>
      </div>
    </section>

    <section class="section">
      <div class="container">
        <article class="prose-card">${renderLegalBannerForLegalPage()}
          <h2>1. Objeto del servicio</h2>
          <p>
            Mandil es una plataforma web de gestión gastronómica orientada a comercios y emprendimientos alimenticios de la República Argentina. Según el plan contratado, brinda herramientas de estandarización de recetas y cálculo de costos, control de compras e inventario, punto de venta, arqueo de caja, gestión de mesas/producción y emisión de comprobantes electrónicos ante ARCA.
          </p>

          <h2>2. Alta de cuenta y prueba gratuita</h2>
          <p>
            El acceso inicial al plan <strong>Recetas y Costos</strong> incluye un período de prueba gratuito de <strong>30 días corridos</strong> para cuentas nuevas, sin requerir tarjeta de crédito. El alta se realiza de forma asistida: tras recibir la solicitud por el sitio web, enviamos las credenciales al correo indicado en ${contact.activationSla}.
          </p>
          <p>
            El cliente es responsable de la confidencialidad de sus contraseñas, PINs de empleados y permisos asignados a cada usuario dentro de su local.
          </p>

          <h2>3. Planes, precios e impuestos</h2>
          <p>
            Todos los precios publicados en <a href="/#planes">mandilapp.com/#planes</a> están expresados en pesos argentinos (ARS) y son <strong>precios finales</strong>. Mandil factura como ${billing.taxRegime} y emite <strong>${billing.invoiceType}</strong>: el comprobante no discrimina IVA y no genera crédito fiscal para quien lo recibe. El beneficio de precio de lanzamiento garantiza el valor contratado por 12 meses desde la activación del plan pago, sujeto a mantener la suscripción vigente.
          </p>
          <ul>
            <li><strong>Plan mensual:</strong> se abona por mes adelantado y se renueva mensualmente salvo cancelación previa.</li>
            <li><strong>Plan anual:</strong> se abona en un pago anual adelantado con 20 % de descuento respecto del valor mensual vigente.</li>
          </ul>

          <h2>4. Cancelación y baja sin permanencia</h2>
          <p>
            Mandil no impone plazos mínimos de permanencia ni cargos por cancelación. El cliente puede solicitar la baja en cualquier momento antes de la fecha de renovación sin iniciar sesión a través del <a href="/baja/">formulario de baja</a> o escribiendo a <a href="mailto:${contact.email}">${contact.email}</a>. En suscripciones mensuales no se cobrará el período siguiente; en suscripciones anuales el acceso permanece activo hasta completar el ciclo ya abonado.
          </p>

          <h2>5. Propiedad de los datos y exportación</h2>
          <p>
            Todos los datos cargados por el cliente (recetas, insumos, precios, ventas, proveedores, clientes y movimientos) son de exclusiva propiedad del cliente. Antes de concretar la baja, el cliente puede solicitar por correo una copia de sus datos en formato CSV, que Mandil envía a la dirección registrada. El tratamiento de datos personales y fiscales se rige por nuestra <a href="/privacidad/">Política de Privacidad (Ley 25.326)</a>.
          </p>

          <h2>6. Facturación electrónica ARCA y obligaciones fiscales</h2>
          <p>
            La integración de facturación electrónica ante ARCA (incluida a partir del plan <strong>Local en Marcha</strong>) actúa como herramienta técnica de conexión mediante la delegación del servicio de factura electrónica y el punto de venta que el contribuyente habilita ante ARCA con su clave fiscal. La veracidad de los datos fiscales, la condición frente al IVA, las alícuotas aplicables y el cumplimiento tributario ante ARCA son responsabilidad exclusiva del comercio titular.
          </p>

          <h2>7. Disponibilidad y soporte</h2>
          <p>
            Trabajamos para mantener la plataforma disponible y segura de forma continua. El soporte técnico se brinda desde Argentina por correo en <a href="mailto:${contact.email}">${contact.email}</a> de ${contact.supportHours}.
          </p>

          <h2>8. Ley aplicable y jurisdicción</h2>
          <p>
            Estos Términos se rigen por las leyes de la República Argentina. Ante cualquier controversia derivada del uso del servicio, las partes se someten a la jurisdicción de ${jurisdiccionText}, sin perjuicio de las normas de orden público de defensa del consumidor cuando correspondan.
          </p>
        </article>
      </div>
    </section>
  </main>

${renderFooter({ isHome: false })}

${renderTrialModal()}
</body>
</html>
`;
}

function buildPrivacidadPage() {
  const head = renderHead({
    title: 'Política de privacidad (Ley 25.326) — Mandil Argentina',
    description:
      'Política de privacidad y protección de datos personales y fiscales de Mandil conforme a la Ley 25.326 de la República Argentina.',
    canonicalPath: '/privacidad/',
    robots: 'index, follow',
  });

  return `<!DOCTYPE html>
<html lang="es-AR">
${head}
<body>
  <a class="skip-link" href="#contenido-principal">Saltar al contenido principal</a>

${renderHeader({ isHome: false })}

  <main id="contenido-principal">
    <section class="page-hero">
      <div class="container">
        <nav aria-label="Ruta de navegación">
          <ol class="breadcrumb">
            <li><a href="/">Inicio</a></li>
            <li aria-hidden="true">/</li>
            <li aria-current="page">Política de privacidad</li>
          </ol>
        </nav>
        <h1 class="section-title">Política de privacidad y protección de datos</h1>
        <p class="section-lead" style="margin-block-start:var(--space-3);">
          Conforme a la Ley Nacional N.° 25.326 de Protección de Datos Personales (República Argentina) y su Decreto Reglamentario 1558/2001.
        </p>
      </div>
    </section>

    <section class="section">
      <div class="container">
        <article class="prose-card">${renderLegalBannerForLegalPage()}
          <h2>1. Datos personales y fiscales que recolectamos</h2>
          <p>
            Según cómo interactúes con Mandil, tratamos únicamente los datos necesarios para brindar el servicio:
          </p>
          <ul>
            <li><strong>Solicitud de prueba, contacto o baja web:</strong> nombre, correo electrónico, nombre del local y consulta enviada voluntariamente.</li>
            <li><strong>Operación dentro de la plataforma:</strong> usuarios y roles del local, recetas, insumos, proveedores, compras, ventas, movimientos de caja y clientes que el comercio cargue voluntariamente.</li>
            <li><strong>Datos fiscales y ARCA (si activás facturación electrónica):</strong> razón social, CUIT, condición frente al IVA, punto de venta y delegación del servicio de factura electrónica ante ARCA.</li>
          </ul>

          <h2>2. Finalidad del tratamiento</h2>
          <p>
            Utilizamos tus datos exclusivamente para: (a) gestionar tu solicitud de alta asistida y enviarte credenciales; (b) prestar las funciones de gestión gastronómica y facturación electrónica contratadas; (c) brindar soporte técnico, procesar solicitudes de baja y avisos operativos del servicio; y (d) cumplir obligaciones legales y tributarias vigentes en Argentina. <strong>No vendemos ni cedemos tus datos ni tus recetas a terceros con fines comerciales.</strong>
          </p>

          <h2>3. Seguridad y confidencialidad</h2>
          <p>
            Adoptamos medidas técnicas y organizativas razonables para resguardar la integridad y confidencialidad de la información: comunicaciones cifradas por HTTPS/TLS, contraseñas protegidas con hash criptográfico, aislamiento lógico por comercio (multi-tenant) y control de acceso por roles.
          </p>

          <h2>4. Proveedores tecnológicos (encargados de tratamiento)</h2>
          <p>
            Para operar el sitio y la plataforma utilizamos proveedores de infraestructura cloud, base de datos y entrega de formularios sujetos a estándares de seguridad y confidencialidad. Algunos de estos proveedores pueden alojar los datos en servidores ubicados fuera de la República Argentina. Al aceptar esta política prestás tu consentimiento expreso para esa transferencia, en los términos del artículo 12 de la Ley 25.326 y su Decreto Reglamentario 1558/2001, únicamente para el alojamiento técnico del servicio.
          </p>

          <h2>5. Conservación, exportación y eliminación de datos</h2>
          <p>
            Conservamos tus datos mientras tu cuenta permanezca activa. Ante una solicitud de baja desde <a href="/baja/">mandilapp.com/baja/</a> o por correo, podés pedirnos una copia de tu información en formato CSV y te la enviamos por correo. Tras la baja definitiva, eliminamos tus datos operativos a pedido en un plazo máximo de 30 días corridos, manteniendo únicamente aquellos registros mínimos que exijan normas legales o impositivas por el plazo que dichas normas establezcan.
          </p>

          <h2>6. Tus derechos (Ley 25.326)</h2>
          <p>
            Como titular de los datos personales tenés derecho a solicitar en cualquier momento el <strong>acceso</strong> gratuito (en intervalos no inferiores a seis meses, salvo interés legítimo acreditado), así como la <strong>rectificación, actualización o supresión</strong> de tus datos escribiendo a <a href="mailto:${contact.email}">${contact.email}</a> con asunto <em>"Protección de datos — Ley 25.326"</em>. Respondemos dentro de los plazos legales vigentes (10 días corridos para acceso y 5 días hábiles para rectificación o supresión).
          </p>

          <h2>7. Órgano de control (AAIP)</h2>
          <p>
            La <strong>Agencia de Acceso a la Información Pública (AAIP)</strong>, en su carácter de Órgano de Control de la Ley N.° 25.326, tiene la atribución de atender las denuncias y reclamos que interpongan quienes resulten afectados en sus derechos por incumplimiento de las normas vigentes en materia de protección de datos personales.
          </p>
        </article>
      </div>
    </section>
  </main>

${renderFooter({ isHome: false })}

${renderTrialModal()}
</body>
</html>
`;
}

function buildContactoPage() {
  const head = renderHead({
    title: 'Contacto y soporte — Mandil Argentina',
    description:
      'Contacto directo con el equipo de Mandil en Argentina: soporte para recetas, costos, migración desde Excel y configuración de ARCA.',
    canonicalPath: '/contacto/',
    robots: 'index, follow',
  });

  const whatsappLine = legal.whatsapp
    ? `\n              <li><strong>WhatsApp comercial y soporte:</strong> <a href="https://wa.me/${legal.whatsapp.replace(/\D/g, '')}" target="_blank" rel="noopener noreferrer">${escapeHtml(legal.whatsappDisplay || legal.whatsapp)}</a></li>`
    : '';

  return `<!DOCTYPE html>
<html lang="es-AR">
${head}
<body>
  <a class="skip-link" href="#contenido-principal">Saltar al contenido principal</a>

${renderHeader({ isHome: false })}

  <main id="contenido-principal">
    <section class="page-hero">
      <div class="container">
        <nav aria-label="Ruta de navegación">
          <ol class="breadcrumb">
            <li><a href="/">Inicio</a></li>
            <li aria-hidden="true">/</li>
            <li aria-current="page">Contacto</li>
          </ol>
        </nav>
        <h1 class="section-title">Hablá directo con el equipo de Mandil</h1>
        <p class="section-lead" style="margin-block-start:var(--space-3);">
          Desarrollado y atendido desde Argentina. Respondemos dudas sobre recetas, migración desde Excel, impresoras y configuración de ARCA.
        </p>
      </div>
    </section>

    <section class="section">
      <div class="container">
        <div class="editorial-split">
          <div class="prose-card" style="max-inline-size:none;">
            <h2>Canales de atención</h2>
            <ul>
              <li><strong>Correo oficial y soporte:</strong> <a href="mailto:${contact.email}">${contact.email}</a></li>
              <li><strong>Horario de respuesta:</strong> ${contact.supportHours} · Alta asistida en ${contact.activationSla}.</li>${whatsappLine}
              <li><strong>Demo interactiva:</strong> <a href="${urls.demo}" target="_blank" rel="noopener noreferrer">demo.mandilapp.com</a></li>
              <li><strong>Baja de suscripción:</strong> <a href="/baja/">Solicitar baja sin iniciar sesión</a></li>
            </ul>

            <h2>Quién está detrás de Mandil</h2>
            <p>
              Mandil nació para resolver un problema concreto de los locales gastronómicos independientes en Argentina: saber cuánto cuesta realmente cada plato cuando cambian los precios de los proveedores, sin depender de planillas rotas ni pagar sistemas complejos hechos para cadenas grandes.
            </p>${renderLegalBannerForLegalPage()}

            <div class="contact-trial-callout">
              <div>
                <strong>¿Querés probar Mandil gratis 30 días?</strong>
                <p>El alta de prueba de Recetas y Costos se pide en 30 segundos sin tarjeta.</p>
              </div>
              <button
                type="button"
                class="btn btn--primary"
                command="show-modal"
                commandfor="access-modal"
                data-open-modal="access-modal"
                data-plan="${escapeHtml(plans.recetas.planValue)}"
              >
                ${cta.trialLabel}
              </button>
            </div>
          </div>

          <div class="prose-card" style="max-inline-size:none;">
            <h2>Escribinos tu consulta</h2>
            <p>
              ¿Tenés una duda sobre migración, impresoras, ARCA o cómo se adapta a tu local? Dejanos tu mensaje y te respondemos desde <code>${contact.email}</code>.
            </p>

            <form
              id="contact-form"
              data-web3forms="contact"
              action="${urls.web3formsEndpoint}"
              method="POST"
              class="form-grid"
              novalidate
            >
              <input type="hidden" name="access_key" value="${urls.web3formsKey}">
              <input type="hidden" name="from_name" value="Mandil — Consulta web">
              <input type="hidden" name="subject" value="Nueva consulta desde /contacto/ — Mandil">
              <input type="checkbox" name="botcheck" tabindex="-1" autocomplete="off" aria-hidden="true" hidden>

              <div class="field">
                <label for="contact-name">Tu nombre <span aria-hidden="true">*</span></label>
                <input id="contact-name" name="name" type="text" class="input" required minlength="2" autocomplete="name" enterkeyhint="next" data-error="contact-name-error" placeholder="Ej.: Sofía Gómez">
                <div id="contact-name-error" class="error-msg"><span role="img" aria-label="Error">!</span> Ingresá tu nombre (mínimo 2 letras).</div>
              </div>

              <div class="field">
                <label for="contact-email">Correo electrónico <span aria-hidden="true">*</span></label>
                <input id="contact-email" name="email" type="email" class="input" required autocomplete="email" autocorrect="off" autocapitalize="none" spellcheck="false" enterkeyhint="next" data-error="contact-email-error" placeholder="sofia@tulocal.com">
                <div id="contact-email-error" class="error-msg"><span role="img" aria-label="Error">!</span> Ingresá un correo válido.</div>
              </div>

              <div class="field">
                <label for="contact-message">Mensaje <span aria-hidden="true">*</span></label>
                <textarea id="contact-message" name="message" class="textarea" required minlength="10" rows="4" data-error="contact-message-error" placeholder="Contanos qué necesitás consultar sobre tu local, impresoras, Excel o ARCA..."></textarea>
                <div id="contact-message-error" class="error-msg"><span role="img" aria-label="Error">!</span> Escribí tu consulta (mínimo 10 caracteres).</div>
              </div>

              <div class="form-error-banner" data-form-error role="alert" hidden></div>

              <div>
                <button type="submit" class="btn btn--primary" data-form-submit>Enviar consulta</button>
              </div>
              <p class="modal-legal-note">
                Al enviar aceptás nuestros <a href="/terminos/">Términos y condiciones</a> y la <a href="/privacidad/">Política de privacidad (Ley 25.326)</a>.
              </p>
            </form>

            <div class="form-success" data-form-success hidden tabindex="-1">
              <h2>¡Recibimos tu consulta!</h2>
              <p data-form-success-text>
                Te respondemos a tu correo desde ${contact.email} en horario hábil (${contact.supportHours}).
              </p>
            </div>
          </div>
        </div>
      </div>
    </section>
  </main>

${renderFooter({ isHome: false })}

${renderTrialModal()}
</body>
</html>
`;
}

function buildBajaPage() {
  const head = renderHead({
    title: 'Dar de baja la suscripción — Mandil Argentina',
    description:
      'Solicitá la baja de tu suscripción de Mandil sin iniciar sesión, sin permanencia y sin penalidades. Pedí una copia de tus datos en CSV antes de cerrar.',
    canonicalPath: '/baja/',
    robots: 'index, follow',
  });

  return `<!DOCTYPE html>
<html lang="es-AR">
${head}
<body>
  <a class="skip-link" href="#contenido-principal">Saltar al contenido principal</a>

${renderHeader({ isHome: false })}

  <main id="contenido-principal">
    <section class="page-hero">
      <div class="container">
        <nav aria-label="Ruta de navegación">
          <ol class="breadcrumb">
            <li><a href="/">Inicio</a></li>
            <li aria-hidden="true">/</li>
            <li aria-current="page">Dar de baja</li>
          </ol>
        </nav>
        <h1 class="section-title">Dar de baja tu suscripción</h1>
        <p class="section-lead" style="margin-block-start:var(--space-3);">
          Sin permanencia ni multas. Podés pedir la cancelación directamente desde acá sin iniciar sesión.
        </p>
      </div>
    </section>

    <section class="section">
      <div class="container">
        <div class="editorial-split">
          <div class="prose-card" style="max-inline-size:none;">
            <h2>Qué pasa cuando pedís la baja</h2>
            <ul>
              <li><strong>Frenamos la renovación:</strong> si tenés plan mensual, no se vuelve a cobrar el mes siguiente. Si tenés plan anual, mantenés acceso hasta completar el período ya abonado.</li>
              <li><strong>Confirmación por correo:</strong> te confirmamos la recepción y el cierre desde <a href="mailto:${contact.email}">${contact.email}</a> en ${contact.activationSla}.</li>
              <li><strong>Tus datos son tuyos:</strong> antes de cerrar la cuenta te enviamos por correo una copia de tus recetas, insumos, productos y registros en CSV, conforme a nuestra <a href="/privacidad/">Política de privacidad (Ley 25.326)</a>.</li>
            </ul>
          </div>

          <div class="prose-card" style="max-inline-size:none;">
            <h2>Formulario de baja</h2>
            <p>
              Ingresá el correo registrado en tu cuenta y el nombre de tu local para procesar la cancelación.
            </p>

            <form
              id="cancel-form"
              data-web3forms="cancel"
              action="${urls.web3formsEndpoint}"
              method="POST"
              class="form-grid"
              novalidate
            >
              <input type="hidden" name="access_key" value="${urls.web3formsKey}">
              <input type="hidden" name="from_name" value="Mandil — Solicitud de Baja">
              <input type="hidden" name="subject" value="Solicitud de baja de suscripción — Mandil">
              <input type="checkbox" name="botcheck" tabindex="-1" autocomplete="off" aria-hidden="true" hidden>

              <div class="field">
                <label for="cancel-email">Correo electrónico de la cuenta <span aria-hidden="true">*</span></label>
                <input id="cancel-email" name="email" type="email" class="input" required autocomplete="email" autocorrect="off" autocapitalize="none" spellcheck="false" enterkeyhint="next" data-error="cancel-email-error" placeholder="sofia@tulocal.com">
                <div id="cancel-email-error" class="error-msg"><span role="img" aria-label="Error">!</span> Ingresá el correo válido de tu cuenta.</div>
              </div>

              <div class="field">
                <label for="cancel-business">Nombre del local <span aria-hidden="true">*</span></label>
                <input id="cancel-business" name="business" type="text" class="input" required minlength="2" autocomplete="organization" enterkeyhint="done" data-error="cancel-business-error" placeholder="Ej.: Rotisería del Barrio">
                <div id="cancel-business-error" class="error-msg"><span role="img" aria-label="Error">!</span> Ingresá el nombre del local.</div>
              </div>

              <div class="form-error-banner" data-form-error role="alert" hidden></div>

              <div>
                <button type="submit" class="btn btn--primary" data-form-submit>Solicitar baja</button>
              </div>
              <p class="modal-legal-note">
                También podés escribirnos directo a <a href="mailto:${contact.email}">${contact.email}</a>. Consultá los <a href="/terminos/">Términos y condiciones</a>.
              </p>
            </form>

            <div class="form-success" data-form-success hidden tabindex="-1">
              <h2>Registramos tu solicitud de baja</h2>
              <p data-form-success-text>
                Recibimos tu pedido. Te enviamos confirmación por correo desde ${contact.email} en ${contact.activationSla}.
              </p>
            </div>
          </div>
        </div>
      </div>
    </section>
  </main>

${renderFooter({ isHome: false })}

${renderTrialModal()}
</body>
</html>
`;
}

function buildSitemapXml() {
  const today = '2026-11-30';
  const staticUrls = [
    { path: '/', freq: 'weekly', prio: '1.0', hreflang: true },
    ...RUBROS.map((r) => ({ path: `/rubros/${r.slug}/`, freq: 'monthly', prio: '0.85' })),
    { path: '/contacto/', freq: 'monthly', prio: '0.6' },
    { path: '/baja/', freq: 'yearly', prio: '0.4' },
    { path: '/terminos/', freq: 'yearly', prio: '0.4' },
    { path: '/privacidad/', freq: 'yearly', prio: '0.4' },
  ];

  const entries = staticUrls
    .map((u) => {
      const loc = `${urls.site}${u.path}`;
      const alternates = u.hreflang
        ? `\n    <xhtml:link rel="alternate" hreflang="es-AR" href="${loc}" />\n    <xhtml:link rel="alternate" hreflang="x-default" href="${loc}" />`
        : '';
      return `  <url>
    <loc>${loc}</loc>
    <lastmod>${today}</lastmod>
    <changefreq>${u.freq}</changefreq>
    <priority>${u.prio}</priority>${alternates}
  </url>`;
    })
    .join('\n');

  return `<?xml version="1.0" encoding="UTF-8"?>
<urlset
  xmlns="http://www.sitemaps.org/schemas/sitemap/0.9"
  xmlns:xhtml="http://www.w3.org/1999/xhtml"
>
${entries}
</urlset>
`;
}

function buildLlmsTxt() {
  return `# ${brand.name} (${brand.country}) — ${brand.slogan}

> Software gastronómico diseñado en Argentina para locales independientes: cafeterías, rotiserías, panaderías, hamburgueserías, bares de barrio y casas de viandas/delivery. Sitio oficial: ${urls.site}/

## Propuesta y prueba gratuita
- **Marca:** ${brand.name} (${brand.country}) — contacto oficial: \`${contact.email}\`.
- **Prueba gratis (30 días, sin tarjeta):** plan **${plans.recetas.name}**, con alta asistida en ${contact.activationSla}.
- **Facturación electrónica ARCA:** incluida desde el plan **${plans.local.name}** (Monotributo y Responsable Inscripto).
- **Demo interactiva:** ${urls.demo}

## Planes en Argentina (precios finales en pesos argentinos ARS, ${billing.invoiceType} sin IVA discriminado, precio de lanzamiento congelado por 12 meses)
- **${plans.recetas.name}:** 30 días gratis sin tarjeta. Luego **${formatARS(plans.recetas.monthly)}/mes** (${formatARS(plans.recetas.annualMonthly)}/mes en pago anual de ${formatARS(plans.recetas.annualTotal)}).
- **${plans.local.name}:** **${formatARS(plans.local.monthly)}/mes** (${formatARS(plans.local.annualMonthly)}/mes en pago anual de ${formatARS(plans.local.annualTotal)}) — suma POS offline, stock automático, arqueo de caja y facturación electrónica ARCA incluida.
- **${plans.salon.name}:** **${formatARS(plans.salon.monthly)}/mes** (${formatARS(plans.salon.annualMonthly)}/mes en pago anual de ${formatARS(plans.salon.annualTotal)}) — suma mesas con celular para mozos, comandas de cocina y producción por lotes.
- **Cancelación:** sin permanencia ni cargos por baja (${urls.site}/baja/); copia de tus datos en CSV a pedido antes de cerrar la cuenta.

## Enlaces principales
- [Inicio](${urls.site}/)
${RUBROS.map((r) => `- [${r.cardTitle}](${urls.site}/rubros/${r.slug}/)`).join('\n')}
- [Demo interactiva](${urls.demo})
- [Contacto](${urls.site}/contacto/)
- [Dar de baja](${urls.site}/baja/)
- [Términos y condiciones](${urls.site}/terminos/)
- [Política de privacidad (Ley 25.326)](${urls.site}/privacidad/)
`;
}

function writeOut(relPath, content) {
  const fullPath = path.join(WEBSITE_ROOT, relPath);
  fs.mkdirSync(path.dirname(fullPath), { recursive: true });
  fs.writeFileSync(fullPath, content, 'utf8');
  return { relPath, fullPath, content };
}

// ===== 1. Generate all pages and metadata =====
const outputs = [
  writeOut('index.html', buildHomePage()),
  ...RUBROS.map((r) => writeOut(`rubros/${r.slug}/index.html`, buildRubroPage(r))),
  writeOut('terminos/index.html', buildTerminosPage()),
  writeOut('privacidad/index.html', buildPrivacidadPage()),
  writeOut('contacto/index.html', buildContactoPage()),
  writeOut('baja/index.html', buildBajaPage()),
  writeOut('sitemap.xml', buildSitemapXml()),
  writeOut('llms.txt', buildLlmsTxt()),
];

// Browser modules for scripts/main.js, generated so client copy and formatting
// come from the same sources as the HTML. Kept out of `outputs`: they are code,
// not page copy, so the copy checks below do not apply to them.
const GENERATED_JS_HEADER = (source) =>
  `// Generated by website/src/build.mjs from ${source}. Do not edit; run \`node website/src/build.mjs\`.\n`;

function buildClientConfigJs() {
  const clientConfig = {
    contactEmail: contact.email,
    activationSla: contact.activationSla,
    defaultPlan: plans.recetas.planValue,
    web3formsEndpoint: urls.web3formsEndpoint,
  };
  return `${GENERATED_JS_HEADER('src/site.config.mjs')}\nexport const CLIENT_CONFIG = Object.freeze(${JSON.stringify(clientConfig, null, 2)});\n`;
}

writeOut('scripts/site-config.js', buildClientConfigJs());
writeOut(
  'scripts/format.js',
  `${GENERATED_JS_HEADER('src/format.mjs')}\n${fs.readFileSync(path.join(__dirname, 'format.mjs'), 'utf8')}`
);

// ===== 2. Strict Build Checks (fail loudly on any violation) =====
const errors = [];

const CAFETERIA_TERMS = [
  /caf[eé]\s+con\s+leche/i,
  /flat\s+white/i,
  /espresso/i,
  /latte/i,
  /screen-recetas/i,
  /screen-pos/i,
  /screen-arqueo/i,
  /crop-receta/i,
  /crop-pos/i,
  /crop-arqueo/i,
];

for (const { relPath, content } of outputs) {
  // Check 1: Zero "[Completar" placeholders in output
  if (content.includes('[Completar')) {
    errors.push(`[Placeholder] Found "[Completar" in ${relPath}`);
  }

  // Check 2: No breakable "$" + ASCII space + digit in HTML/TXT
  if (/\$ \d/.test(content)) {
    errors.push(`[ARS Format] Found breakable "$ " before digit in ${relPath}`);
  }

  // Check 3: A Factura C (Monotributo) seller publishes final prices only, never "+ IVA" or "más IVA"
  if (billing.invoiceType === 'Factura C' && /\+[\s ]*IVA|más IVA|netos? más/i.test(content)) {
    errors.push(`[IVA] ${billing.taxRegime} publishes final prices; found "+ IVA"/"más IVA" in ${relPath}`);
  }

  if (relPath.endsWith('.html')) {
    // Check 4: Valid JSON-LD
    for (const m of content.matchAll(/<script type="application\/ld\+json">([\s\S]*?)<\/script>/g)) {
      try {
        JSON.parse(m[1]);
      } catch (err) {
        errors.push(`[JSON-LD] Invalid JSON-LD in ${relPath}: ${err.message}`);
      }
    }

    // Check 5: Identical nav items + unified trial CTA + Dar de baja footer link
    for (const item of NAV_ITEMS) {
      if (!content.includes(`>${item.label}</a>`)) {
        errors.push(`[Nav] Missing nav item "${item.label}" in ${relPath}`);
      }
    }
    if (!content.includes(cta.trialLabel)) {
      errors.push(`[CTA] Missing canonical trial CTA "${cta.trialLabel}" in ${relPath}`);
    }
    if (!content.includes('href="/baja/">Dar de baja</a>')) {
      errors.push(`[Footer] Missing "Dar de baja" link in ${relPath}`);
    }

    // Check 6: Non-cafeteria rubro pages must not mention cafeteria products or screenshots
    if (relPath.startsWith('rubros/') && !relPath.startsWith('rubros/cafeterias/')) {
      // Strip header/footer/other-rubros nav so "Cafeterías" link in nav/footer isn't falsely flagged
      const mainMatch = content.match(/<main[^>]*>([\s\S]*?)<\/main>/);
      const mainBody = mainMatch ? mainMatch[1].replace(/<section class="section section--alt">[\s\S]*?<\/section>/, '') : content;
      for (const rx of CAFETERIA_TERMS) {
        if (rx.test(mainBody)) {
          errors.push(`[Rubro Isolation] Found cafeteria term ${rx} in ${relPath}`);
        }
      }
    }

    // Check 7: Home hero must not mention "Local en Marcha"
    if (relPath === 'index.html') {
      const heroMatch = content.match(/<section class="hero-wrap"[\s\S]*?<\/section>/);
      if (heroMatch && /Local en Marcha/i.test(heroMatch[0])) {
        errors.push(`[Hero] Found "Local en Marcha" inside home hero section`);
      }
    }
  }
}

if (errors.length) {
  console.error('BUILD CHECK FAILED:\n- ' + errors.join('\n- '));
  process.exit(1);
}

console.log(`Built and verified ${outputs.length} files cleanly (0 errors).`);
