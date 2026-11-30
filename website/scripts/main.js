/**
 * Mandil Commercial Website — Interactive behavior & progressive enhancements.
 * Implements modern web platform patterns with feature-detected fallbacks.
 */

// 1. Conditional Popover API polyfill (only when native support is missing)
if (!Object.hasOwn(HTMLElement.prototype, 'popover')) {
  import('https://unpkg.com/@oddbird/popover-polyfill@latest/dist/popover.min.js').catch(() => {
    // Graceful no-op offline; header stays functional via anchor navigation.
  });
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

    const wasOpen = menu.matches(':popover-open') || menu.classList.contains(':popover-open');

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
  const modalForm = document.getElementById('early-access-form');
  const modalSuccess = document.getElementById('early-access-success');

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

    if (modalForm && modalSuccess && !modalSuccess.hidden) {
      modalSuccess.hidden = true;
      modalForm.hidden = false;
      modalForm.reset();
    }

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

// ===== Native Modal Dialog with Invoker & Light-Dismiss Fallbacks =====
function initDialogs() {
  const supportsInvoker = 'commandForElement' in HTMLButtonElement.prototype;
  const supportsClosedBy = 'closedBy' in HTMLDialogElement.prototype;
  const modal = document.getElementById('access-modal');
  const planField = document.getElementById('lead-plan');
  const planSummary = document.getElementById('modal-plan-summary');
  const form = document.getElementById('early-access-form');
  const successBox = document.getElementById('early-access-success');
  const errorBox = document.getElementById('early-access-error');

  if (!modal) return;

  const prepareModalForTrigger = (trigger) => {
    const presetPlan = trigger.dataset.plan || 'Recetas y Costos (30 días gratis)';
    if (planField) {
      planField.value = presetPlan;
    }
    if (planSummary) {
      planSummary.textContent = presetPlan;
    }
    if (errorBox) {
      errorBox.hidden = true;
      errorBox.textContent = '';
    }
    if (form && successBox && !successBox.hidden) {
      successBox.hidden = true;
      form.hidden = false;
      form.reset();
    }
  };

  document.addEventListener('click', (event) => {
    const openBtn = event.target.closest('[data-open-modal]');
    if (openBtn) {
      const targetDialog = document.getElementById(openBtn.dataset.openModal);
      if (targetDialog instanceof HTMLDialogElement) {
        prepareModalForTrigger(openBtn);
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

  modal.addEventListener('close', () => {
    modal.returnValue = '';
  });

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

// ===== Deferred Accessible Form Validation (forms + validate-input-after-interaction guides) =====
function initEarlyAccessForm() {
  const form = document.getElementById('early-access-form');
  const successBox = document.getElementById('early-access-success');
  const successText = document.getElementById('early-access-success-text');
  const errorBox = document.getElementById('early-access-error');
  const submitBtn = document.getElementById('early-access-submit');
  if (!form || !successBox) return;

  const WEB3FORMS_ENDPOINT = form.getAttribute('action') || 'https://api.web3forms.com/submit';
  const REQUEST_TIMEOUT_MS = 12000;
  const defaultSubmitLabel = submitBtn ? submitBtn.textContent.trim() : 'Pedir activación gratis';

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
    const name = String(formData.get('name') || '').trim();
    const business = String(formData.get('business') || '').trim();
    const email = String(formData.get('email') || '').trim();
    const plan = String(formData.get('plan') || 'Recetas y Costos (30 días gratis)').trim();

    const payload = {
      access_key: String(formData.get('access_key') || '').trim(),
      subject: `Mandil — Alta asistida: ${business || name} (${plan})`,
      from_name: String(formData.get('from_name') || 'Mandil — Web Comercial'),
      replyto: email,
      botcheck: formData.get('botcheck') ? 'true' : '',
      name,
      business,
      email,
      plan,
      source: window.location.pathname,
    };

    const controller = new AbortController();
    const timeoutId = window.setTimeout(() => controller.abort(), REQUEST_TIMEOUT_MS);
    setSubmitting(true);

    try {
      const response = await fetch(WEB3FORMS_ENDPOINT, {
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
        throw new Error(result?.message || 'No pudimos registrar tu pedido en este momento.');
      }

      if (successText) {
        successText.textContent = `Recibimos el pedido de ${business || name} (${plan}). En menos de 24 hs hábiles te enviamos tus credenciales a ${email} desde contacto@mandilapp.com.`;
      }

      form.hidden = true;
      successBox.hidden = false;
      successBox.focus();
    } catch (error) {
      const isTimeout = error instanceof DOMException && error.name === 'AbortError';
      setErrorBanner(
        isTimeout
          ? 'La conexión tardó demasiado. Revisá tu señal y volvé a intentar o escribinos a contacto@mandilapp.com.'
          : 'No pudimos enviar tu pedido ahora. Volvé a intentar en unos segundos o escribinos a contacto@mandilapp.com.'
      );
    } finally {
      window.clearTimeout(timeoutId);
      setSubmitting(false);
    }
  });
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

  const currency = new Intl.NumberFormat('es-AR', {
    style: 'currency',
    currency: 'ARS',
    maximumFractionDigits: 0,
  });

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
      numbers.textContent = `Costo: ${currency.format(newCost)} · Venta: ${currency.format(item.salePrice)}`;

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

document.addEventListener('DOMContentLoaded', () => {
  initHeaderScrollHide();
  initNavbar();
  initHeroEmailForm();
  initBillingToggle();
  initDialogs();
  initEarlyAccessForm();
  initMarginSimulator();
});
