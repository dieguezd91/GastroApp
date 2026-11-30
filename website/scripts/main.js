/**
 * Mandil Commercial Website — Interactive behavior & progressive enhancements.
 * Implements modern web platform patterns with feature-detected fallbacks.
 */

import { CLIENT_CONFIG } from './site-config.js';
import { formatARS } from './format.js';

const SUPPORTS_POPOVER = 'popover' in HTMLElement.prototype;

// 1. Conditional Popover API polyfill (only when native support is missing)
if (!SUPPORTS_POPOVER) {
  import('https://unpkg.com/@oddbird/popover-polyfill@0.7.3/dist/popover.min.js').catch(() => {
    // Graceful no-op offline; header stays functional via anchor navigation.
  });
}

/**
 * `:popover-open` is an invalid selector (matches() throws) in browsers without
 * the Popover API; the polyfill marks open popovers with a `:popover-open` class instead.
 */
function isPopoverOpen(el) {
  if (SUPPORTS_POPOVER) return el.matches(':popover-open');
  return el.classList.contains(':popover-open');
}

/**
 * Presets the assisted-onboarding modal with a plan and clears stale state
 * left by a previous opening (success view, error banner, field values).
 */
function prepareAccessModal(plan = CLIENT_CONFIG.defaultPlan) {
  const planField = document.getElementById('lead-plan');
  const planSummary = document.getElementById('modal-plan-summary');
  const form = document.getElementById('early-access-form');
  const successBox = document.getElementById('early-access-success');
  const errorBox = document.getElementById('early-access-error');

  if (form && successBox && !successBox.hidden) {
    successBox.hidden = true;
    form.hidden = false;
    form.reset();
  }
  // Assigned after reset(): a hidden input's value is its default value, so reset() never restores it.
  if (planField) {
    planField.value = plan;
  }
  if (planSummary) {
    planSummary.textContent = plan;
  }
  if (errorBox) {
    errorBox.hidden = true;
    errorBox.textContent = '';
  }
}

// ===== Auto-Hide Header Fallback (content-first-noise-reduction guide) =====
function initHeaderScrollHide() {
  if (CSS.supports('container-type', 'scroll-state')) return;
  const bar = document.getElementById('site-header');
  if (!bar) return;

  let lastY = window.scrollY;
  window.addEventListener(
    'scroll',
    () => {
      const maxY = Math.max(0, document.documentElement.scrollHeight - window.innerHeight);
      const y = Math.max(0, Math.min(window.scrollY, maxY));
      if (y === lastY) return;
      bar.classList.toggle('is-hidden', y > lastY && y > bar.offsetHeight);
      lastY = y;
    },
    { passive: true }
  );
}

// ===== Responsive Navigation Measurement (navbar guide) =====
function initNavbar() {
  const header = document.getElementById('site-header');
  const inner = header?.querySelector('.header-inner');
  const menu = document.getElementById('site-menu');
  if (!header || !inner || !menu) return;

  let lastMeasuredWidth = 0;

  const updateLayout = (force = false) => {
    const currentWidth = header.clientWidth;
    const isWide = header.classList.contains('is-wide');

    if (!force && !isWide && currentWidth <= lastMeasuredWidth) return;
    lastMeasuredWidth = currentWidth;

    const wasOpen = isPopoverOpen(menu);

    header.classList.add('is-measuring');
    header.classList.add('is-wide');
    menu.removeAttribute('popover');

    const fits = inner.scrollWidth <= inner.clientWidth + 1;

    if (!fits) {
      header.classList.remove('is-wide');
      menu.setAttribute('popover', 'auto');
      if (wasOpen && typeof menu.showPopover === 'function') {
        try {
          menu.showPopover();
        } catch {
          // Ignore if popover cannot be reopened in current frame
        }
      }
    }

    requestAnimationFrame(() => {
      header.classList.remove('is-measuring');
    });
  };

  menu.addEventListener('click', (event) => {
    const target = event.target.closest('a, button');
    if (!target || header.classList.contains('is-wide')) return;
    if (typeof menu.hidePopover === 'function') {
      try {
        menu.hidePopover();
      } catch {
        // Ignore if already closed
      }
    }
  });

  const ro = new ResizeObserver(() => updateLayout(false));
  ro.observe(header);
  ro.observe(menu);

  if (document.fonts?.ready) {
    document.fonts.ready.then(() => updateLayout(true));
  }
  updateLayout(true);
}

// ===== Hero Inline Email Capture =====
function initHeroEmailForm() {
  const heroForm = document.getElementById('hero-email-form');
  const heroInput = document.getElementById('hero-email-input');
  const heroError = document.getElementById('hero-email-error');
  const modal = document.getElementById('access-modal');
  const modalEmail = document.getElementById('lead-email');
  const modalName = document.getElementById('lead-name');

  if (!heroForm || !heroInput || !heroError || !(modal instanceof HTMLDialogElement)) return;

  heroInput.addEventListener('input', () => {
    if (!heroError.hidden && heroInput.validity.valid) {
      heroError.hidden = true;
      heroInput.removeAttribute('aria-invalid');
    }
  });

  heroForm.addEventListener('submit', (event) => {
    event.preventDefault();
    const email = heroInput.value.trim();
    heroInput.value = email;

    if (!heroInput.checkValidity()) {
      heroError.hidden = false;
      heroInput.setAttribute('aria-invalid', 'true');
      heroInput.focus();
      return;
    }

    heroError.hidden = true;
    heroInput.removeAttribute('aria-invalid');

    prepareAccessModal();

    if (modalEmail) {
      modalEmail.value = email;
      modalEmail.dispatchEvent(new Event('input', { bubbles: true }));
    }

    if (!modal.open) {
      modal.showModal();
    }
    modalName?.focus();
  });
}

// ===== Billing Frequency Switch (Monthly / Annual -20%) =====
function initBillingToggle() {
  const buttons = [...document.querySelectorAll('.billing-btn[data-billing]')];
  if (!buttons.length) return;

  const amounts = document.querySelectorAll('[data-price-monthly][data-price-annual]');
  const notes = document.querySelectorAll('[data-note-monthly][data-note-annual]');
  const annualTotals = document.querySelectorAll('[data-annual-total]');

  const applyBilling = (mode) => {
    const isAnnual = mode === 'annual';
    for (const btn of buttons) {
      btn.setAttribute('aria-pressed', String(btn.dataset.billing === mode));
    }
    for (const el of amounts) {
      el.textContent = isAnnual ? el.dataset.priceAnnual : el.dataset.priceMonthly;
    }
    for (const el of notes) {
      el.textContent = isAnnual ? el.dataset.noteAnnual : el.dataset.noteMonthly;
    }
    for (const el of annualTotals) {
      el.hidden = !isAnnual;
    }
  };

  for (const btn of buttons) {
    btn.addEventListener('click', () => applyBilling(btn.dataset.billing));
  }
}

// ===== Native Modal Dialogs + Light-Dismiss Fallback (dialog + light-dismiss-a-dialog guides) =====
function initDialogs() {
  const supportsInvoker = 'commandForElement' in HTMLButtonElement.prototype;
  const supportsClosedBy = 'closedBy' in HTMLDialogElement.prototype;
  const modal = document.getElementById('access-modal');

  document.addEventListener('click', (event) => {
    const openBtn = event.target.closest('[data-open-modal]');
    if (openBtn) {
      const targetDialog = document.getElementById(openBtn.dataset.openModal);
      if (targetDialog instanceof HTMLDialogElement) {
        if (targetDialog === modal) {
          prepareAccessModal(openBtn.dataset.plan || undefined);
        }
        if (!supportsInvoker && !targetDialog.open) {
          targetDialog.showModal();
        }
      }
      return;
    }

    const closeBtn = event.target.closest('[data-close-modal]');
    if (closeBtn) {
      const targetDialog = document.getElementById(closeBtn.dataset.closeModal);
      if (targetDialog instanceof HTMLDialogElement && targetDialog.open) {
        targetDialog.close('cancel');
      }
    }
  });

  for (const dialog of document.querySelectorAll('dialog')) {
    dialog.addEventListener('close', () => {
      dialog.returnValue = '';
    });
  }

  if (!supportsClosedBy) {
    const isOutside = (e, dialog) => {
      const rect = dialog.getBoundingClientRect();
      return (
        e.clientX < rect.left ||
        e.clientX > rect.right ||
        e.clientY < rect.top ||
        e.clientY > rect.bottom
      );
    };

    for (const dialog of document.querySelectorAll('dialog[closedby="any"]')) {
      let pressedOutside = false;
      dialog.addEventListener('pointerdown', (e) => {
        pressedOutside = isOutside(e, dialog);
      });
      dialog.addEventListener('pointerup', (e) => {
        if (pressedOutside && isOutside(e, dialog)) {
          dialog.close('dismiss');
        }
      });
    }
  }
}

// ===== Accessible Native Lightbox for Full-Screen Product Screenshots =====
function initLightbox() {
  const lightbox = document.getElementById('lightbox-modal');
  const titleEl = document.getElementById('lightbox-title');
  const sourceAvif = document.getElementById('lightbox-source-avif');
  const imgEl = document.getElementById('lightbox-img');
  if (!(lightbox instanceof HTMLDialogElement) || !titleEl || !imgEl) return;

  document.addEventListener('click', (event) => {
    const trigger = event.target.closest('[data-open-lightbox]');
    if (!trigger) return;

    const avifUrl = trigger.dataset.lightboxAvif || '';
    const webpUrl = trigger.dataset.lightboxWebp || '';
    const title = trigger.dataset.lightboxTitle || 'Vista completa';
    const alt = trigger.dataset.lightboxAlt || title;

    titleEl.textContent = title;
    if (sourceAvif) {
      sourceAvif.srcset = avifUrl;
    }
    imgEl.src = webpUrl;
    imgEl.alt = alt;

    if (!lightbox.open) {
      lightbox.showModal();
    }
  });
}

// ===== Shared Deferred Validation + Web3Forms Submission (Trial, Contact, Cancellation) =====
function wireWeb3Form(form, config) {
  const { errorBox, submitBtn, successBox, successText, buildPayload, buildSuccessMessage } = config;
  if (!form || !successBox) return;

  const endpoint = form.getAttribute('action') || CLIENT_CONFIG.web3formsEndpoint;
  const REQUEST_TIMEOUT_MS = 12000;
  const defaultSubmitLabel = submitBtn ? submitBtn.textContent.trim() : 'Enviar';

  const setErrorBanner = (message) => {
    if (!errorBox) return;
    errorBox.textContent = message || '';
    errorBox.hidden = !message;
  };

  const setSubmitting = (submitting) => {
    if (!submitBtn) return;
    submitBtn.disabled = submitting;
    submitBtn.textContent = submitting ? 'Enviando...' : defaultSubmitLabel;
  };

  let supportsUserPseudo = false;
  try {
    supportsUserPseudo = CSS.supports('selector(:user-invalid)');
  } catch {
    supportsUserPseudo = false;
  }

  const fields = [...form.querySelectorAll('input:not([type="hidden"]):not([type="checkbox"]), select, textarea')];

  const syncAria = (field, showError) => {
    const errorId = field.dataset.error;
    const baseDescribedBy = field.dataset.baseDescribedby ?? field.getAttribute('aria-describedby') ?? '';
    if (field.dataset.baseDescribedby === undefined) {
      field.dataset.baseDescribedby = baseDescribedBy;
    }

    if (showError && !field.validity.valid) {
      field.setAttribute('aria-invalid', 'true');
      if (errorId) {
        const merged = [baseDescribedBy, errorId].filter(Boolean).join(' ');
        field.setAttribute('aria-describedby', merged);
      }
      if (!supportsUserPseudo) {
        field.classList.add('user-invalid-fallback');
        field.classList.remove('user-valid-fallback');
      }
    } else {
      field.removeAttribute('aria-invalid');
      if (baseDescribedBy) {
        field.setAttribute('aria-describedby', baseDescribedBy);
      } else {
        field.removeAttribute('aria-describedby');
      }
      if (!supportsUserPseudo) {
        field.classList.remove('user-invalid-fallback');
        if (showError && field.value.trim() !== '' && field.validity.valid) {
          field.classList.add('user-valid-fallback');
        }
      }
    }
  };

  for (const field of fields) {
    field.addEventListener('blur', () => {
      if (field.value.trim() !== '') {
        syncAria(field, true);
      }
    });

    field.addEventListener('input', () => {
      if (field.getAttribute('aria-invalid') === 'true' && field.validity.valid) {
        syncAria(field, false);
      }
    });
  }

  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    setErrorBanner('');

    let firstInvalid = null;
    for (const field of fields) {
      const valid = field.checkValidity();
      syncAria(field, true);
      if (!valid && !firstInvalid) {
        firstInvalid = field;
      }
    }

    if (firstInvalid) {
      firstInvalid.focus();
      return;
    }

    const formData = new FormData(form);
    const payload = buildPayload(formData);

    const controller = new AbortController();
    const timeoutId = window.setTimeout(() => controller.abort(), REQUEST_TIMEOUT_MS);
    setSubmitting(true);

    try {
      const response = await fetch(endpoint, {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          Accept: 'application/json',
        },
        body: JSON.stringify(payload),
        signal: controller.signal,
      });

      const result = await response.json().catch(() => null);
      if (!response.ok || !result?.success) {
        throw new Error(result?.message || 'No pudimos enviar el formulario en este momento.');
      }

      if (successText) {
        successText.textContent = buildSuccessMessage(formData);
      }

      form.hidden = true;
      successBox.hidden = false;
      successBox.focus();
    } catch (error) {
      const isTimeout = error instanceof DOMException && error.name === 'AbortError';
      setErrorBanner(
        isTimeout
          ? `La conexión tardó demasiado. Revisá tu señal y volvé a intentar o escribinos a ${CLIENT_CONFIG.contactEmail}.`
          : `No pudimos enviar tu solicitud ahora. Volvé a intentar en unos segundos o escribinos a ${CLIENT_CONFIG.contactEmail}.`
      );
    } finally {
      window.clearTimeout(timeoutId);
      setSubmitting(false);
    }
  });
}

function initAllForms() {
  // 1. Assisted onboarding modal form (all pages)
  const trialForm = document.getElementById('early-access-form');
  if (trialForm) {
    wireWeb3Form(trialForm, {
      errorBox: document.getElementById('early-access-error'),
      submitBtn: document.getElementById('early-access-submit'),
      successBox: document.getElementById('early-access-success'),
      successText: document.getElementById('early-access-success-text'),
      buildPayload: (fd) => {
        const name = String(fd.get('name') || '').trim();
        const business = String(fd.get('business') || '').trim();
        const email = String(fd.get('email') || '').trim();
        const plan = String(fd.get('plan') || CLIENT_CONFIG.defaultPlan).trim();
        return {
          access_key: String(fd.get('access_key') || '').trim(),
          subject: `Mandil — Alta asistida: ${business || name} (${plan})`,
          from_name: String(fd.get('from_name') || 'Mandil — Web Comercial'),
          replyto: email,
          botcheck: fd.get('botcheck') ? 'true' : '',
          name,
          business,
          email,
          plan,
          source: window.location.pathname,
        };
      },
      buildSuccessMessage: (fd) => {
        const name = String(fd.get('name') || '').trim();
        const business = String(fd.get('business') || '').trim();
        const email = String(fd.get('email') || '').trim();
        const plan = String(fd.get('plan') || CLIENT_CONFIG.defaultPlan).trim();
        return `Recibimos el pedido de ${business || name} (${plan}). En ${CLIENT_CONFIG.activationSla} te enviamos tus credenciales a ${email} desde ${CLIENT_CONFIG.contactEmail}.`;
      },
    });
  }

  // 2. Contact form (/contacto/)
  const contactForm = document.getElementById('contact-form');
  if (contactForm) {
    const card = contactForm.parentElement;
    wireWeb3Form(contactForm, {
      errorBox: contactForm.querySelector('[data-form-error]'),
      submitBtn: contactForm.querySelector('[data-form-submit]'),
      successBox: card?.querySelector('[data-form-success]'),
      successText: card?.querySelector('[data-form-success-text]'),
      buildPayload: (fd) => {
        const name = String(fd.get('name') || '').trim();
        const email = String(fd.get('email') || '').trim();
        const message = String(fd.get('message') || '').trim();
        return {
          access_key: String(fd.get('access_key') || '').trim(),
          subject: `Mandil — Consulta web de ${name}`,
          from_name: String(fd.get('from_name') || 'Mandil — Consulta web'),
          replyto: email,
          botcheck: fd.get('botcheck') ? 'true' : '',
          name,
          email,
          message,
          source: window.location.pathname,
        };
      },
      buildSuccessMessage: (fd) => {
        const name = String(fd.get('name') || '').trim();
        const email = String(fd.get('email') || '').trim();
        return `Gracias, ${name}. Recibimos tu consulta y te respondemos a ${email} desde ${CLIENT_CONFIG.contactEmail}.`;
      },
    });
  }

  // 3. No-login cancellation form (/baja/)
  const cancelForm = document.getElementById('cancel-form');
  if (cancelForm) {
    const card = cancelForm.parentElement;
    wireWeb3Form(cancelForm, {
      errorBox: cancelForm.querySelector('[data-form-error]'),
      submitBtn: cancelForm.querySelector('[data-form-submit]'),
      successBox: card?.querySelector('[data-form-success]'),
      successText: card?.querySelector('[data-form-success-text]'),
      buildPayload: (fd) => {
        const email = String(fd.get('email') || '').trim();
        const business = String(fd.get('business') || '').trim();
        return {
          access_key: String(fd.get('access_key') || '').trim(),
          subject: `Mandil — Solicitud de baja: ${business}`,
          from_name: String(fd.get('from_name') || 'Mandil — Solicitud de Baja'),
          replyto: email,
          botcheck: fd.get('botcheck') ? 'true' : '',
          email,
          business,
          action: 'cancelacion_suscripcion',
          source: window.location.pathname,
        };
      },
      buildSuccessMessage: (fd) => {
        const email = String(fd.get('email') || '').trim();
        const business = String(fd.get('business') || '').trim();
        return `Registramos la solicitud de baja para ${business}. Te enviamos confirmación a ${email} desde ${CLIENT_CONFIG.contactEmail} en ${CLIENT_CONFIG.activationSla}.`;
      },
    });
  }
}

// ===== Interactive Margin & Cost-Increase Simulator =====
function initMarginSimulator() {
  const slider = document.getElementById('cost-increase-slider');
  const deltaOut = document.getElementById('cost-increase-output');
  const resultsEl = document.getElementById('sim-results');
  const summaryEl = document.getElementById('sim-alert-text');
  if (!slider || !deltaOut || !resultsEl || !summaryEl) return;

  const baseProducts = [
    { name: 'Café con leche', baseCost: 1033, salePrice: 4200 },
    { name: 'Hamburguesa Clásica', baseCost: 8500, salePrice: 13900 },
    { name: 'Milanesa Napolitana con fritas', baseCost: 11000, salePrice: 16500 },
  ];

  const render = () => {
    const pct = Number(slider.value);
    deltaOut.textContent = `+${pct} %`;
    let belowTarget = 0;

    const rows = baseProducts.map((item) => {
      const newCost = Math.round(item.baseCost * (1 + pct / 100));
      const marginPct = ((item.salePrice - newCost) / item.salePrice) * 100;

      let pillClass = 'sim-pill--ok';
      let pillLabel = `Margen ${marginPct.toFixed(1).replace('.', ',')} %`;

      if (marginPct < 25) {
        belowTarget += 1;
        pillClass = 'sim-pill--danger';
        pillLabel = `Margen ${marginPct.toFixed(1).replace('.', ',')} % · Crítico`;
      } else if (marginPct < 30) {
        belowTarget += 1;
        pillClass = 'sim-pill--warn';
        pillLabel = `Margen ${marginPct.toFixed(1).replace('.', ',')} % · Alerta`;
      }

      const row = document.createElement('div');
      row.className = 'sim-row';

      const title = document.createElement('strong');
      title.textContent = item.name;

      const meta = document.createElement('div');
      meta.className = 'sim-row-meta tnum';

      const numbers = document.createElement('span');
      numbers.textContent = `Costo: ${formatARS(newCost)} · Venta: ${formatARS(item.salePrice)}`;

      const pill = document.createElement('span');
      pill.className = `sim-pill ${pillClass}`;
      pill.textContent = pillLabel;

      meta.append(numbers, pill);
      row.append(title, meta);
      return row;
    });

    resultsEl.replaceChildren(...rows);

    if (belowTarget === 0) {
      summaryEl.textContent = 'Todos tus platos se mantienen por encima del 30 % de margen objetivo.';
    } else if (belowTarget === 1) {
      summaryEl.textContent = '1 plato quedó debajo del 30 % de margen objetivo.';
    } else {
      summaryEl.textContent = `${belowTarget} platos quedaron debajo del 30 % de margen objetivo.`;
    }
  };

  slider.addEventListener('input', render);
  render();
}

// Each initializer runs in isolation so one failing enhancement never disables the others.
const INITIALIZERS = [
  initHeaderScrollHide,
  initNavbar,
  initHeroEmailForm,
  initBillingToggle,
  initDialogs,
  initLightbox,
  initAllForms,
  initMarginSimulator,
];

function runInitializers() {
  for (const init of INITIALIZERS) {
    try {
      init();
    } catch (error) {
      console.error(`[Mandil] ${init.name} failed:`, error);
    }
  }
}

// Module scripts are deferred, so the DOM may already be parsed when this runs.
if (document.readyState === 'loading') {
  document.addEventListener('DOMContentLoaded', runInitializers);
} else {
  runInitializers();
}
