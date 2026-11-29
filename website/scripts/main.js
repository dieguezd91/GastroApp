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

// ===== Two-State Dark Mode Toggle (modern-web-guidance: dark-mode-toggle) =====
function initThemeToggle() {
  const button = document.getElementById('theme-toggle');
  const meta = document.querySelector('meta[name="color-scheme"]');
  if (!button || !meta) return;

  const STORAGE_KEY = 'color-scheme';
  const darkQuery = window.matchMedia('(prefers-color-scheme: dark)');

  const readStored = () => {
    try {
      const value = localStorage.getItem(STORAGE_KEY);
      return value === 'light' || value === 'dark' ? value : null;
    } catch {
      return null;
    }
  };

  const applyMeta = (value) => {
    meta.content = value === 'light' || value === 'dark' ? value : 'light dark';
  };

  button.addEventListener('click', () => {
    const systemScheme = darkQuery.matches ? 'dark' : 'light';
    const currentRendered = readStored() ?? systemScheme;
    const targetScheme = currentRendered === 'dark' ? 'light' : 'dark';

    try {
      if (targetScheme === systemScheme) {
        localStorage.removeItem(STORAGE_KEY);
      } else {
        localStorage.setItem(STORAGE_KEY, targetScheme);
      }
    } catch {
      // Still apply to the current document even if persistence is blocked
    }

    applyMeta(targetScheme === systemScheme ? null : targetScheme);
  });

  // Stay synced when changed from another tab
  window.addEventListener('storage', (event) => {
    if (event.key === STORAGE_KEY) {
      applyMeta(readStored());
    }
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

// ===== Hero Inline Email Capture (Toast-inspired low-friction funnel) =====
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

// ===== Accessible Tabs (Horizontal + Vertical) with focusgroup fallback + beforematch =====
function initTabs() {
  const supportsFocusGroup = Object.hasOwn(HTMLElement.prototype, 'focusGroup');
  const supportsScrollTimeline = CSS.supports('animation-timeline', 'scroll()');

  for (const container of document.querySelectorAll('[data-tabs]')) {
    const tablist = container.querySelector('[role="tablist"]');
    const tabs = [...container.querySelectorAll('[role="tab"]')];
    const panels = tabs
      .map((tab) => document.getElementById(tab.dataset.tabTarget))
      .filter(Boolean);

    if (!tablist || !tabs.length) continue;

    const isVertical = tablist.getAttribute('aria-orientation') === 'vertical';

    const selectTab = (selectedTab, { moveFocus = false } = {}) => {
      for (const tab of tabs) {
        const isSelected = tab === selectedTab;
        tab.setAttribute('aria-selected', String(isSelected));
        tab.toggleAttribute('focusgroupstart', isSelected);
        if (!supportsFocusGroup) {
          tab.tabIndex = isSelected ? 0 : -1;
        }
      }

      for (const panel of panels) {
        const isTarget = panel.id === selectedTab.dataset.tabTarget;
        if (isTarget) {
          panel.hidden = false;
          panel.setAttribute('tabindex', '0');
        } else {
          panel.hidden = 'until-found';
          panel.removeAttribute('tabindex');
        }
      }

      if (moveFocus) {
        selectedTab.focus();
      }

      if (!isVertical) {
        selectedTab.scrollIntoView({
          block: 'nearest',
          inline: 'nearest',
          container: 'nearest',
        });
      }
    };

    if (!supportsFocusGroup) {
      tabs.forEach((tab) => {
        tab.tabIndex = tab.getAttribute('aria-selected') === 'true' ? 0 : -1;
      });
    }

    tablist.addEventListener('click', (event) => {
      const tab = event.target.closest('[role="tab"]');
      if (tab && tabs.includes(tab)) {
        selectTab(tab);
      }
    });

    tablist.addEventListener('focusin', (event) => {
      const tab = event.target.closest('[role="tab"]');
      if (tab && tabs.includes(tab) && tab.getAttribute('aria-selected') !== 'true') {
        selectTab(tab);
      }
    });

    if (!supportsFocusGroup) {
      tablist.addEventListener('keydown', (event) => {
        const currentIndex = tabs.indexOf(document.activeElement);
        if (currentIndex === -1) return;

        const nextKey = isVertical ? 'ArrowDown' : 'ArrowRight';
        const prevKey = isVertical ? 'ArrowUp' : 'ArrowLeft';

        let nextIndex = null;
        if (event.key === nextKey) nextIndex = (currentIndex + 1) % tabs.length;
        else if (event.key === prevKey) nextIndex = (currentIndex - 1 + tabs.length) % tabs.length;
        else if (event.key === 'Home') nextIndex = 0;
        else if (event.key === 'End') nextIndex = tabs.length - 1;

        if (nextIndex !== null) {
          event.preventDefault();
          selectTab(tabs[nextIndex], { moveFocus: true });
        }
      });
    }

    for (const panel of panels) {
      panel.addEventListener('beforematch', () => {
        const matchingTab = tabs.find((t) => t.dataset.tabTarget === panel.id);
        if (matchingTab) selectTab(matchingTab);
      });
    }

    if (!isVertical && !supportsScrollTimeline && tabs.length > 1) {
      const first = tabs[0];
      const last = tabs[tabs.length - 1];
      const fadeObserver = new IntersectionObserver(
        (entries) => {
          for (const { target, intersectionRatio } of entries) {
            tablist.classList.toggle(
              target === first ? 'more-start' : 'more-end',
              intersectionRatio < 1
            );
          }
        },
        { root: tablist, threshold: 1, rootMargin: '1px' }
      );
      fadeObserver.observe(first);
      fadeObserver.observe(last);
    }
  }
}

// ===== Billing Frequency Switch (Monthly / Annual -20%) =====
function initBillingToggle() {
  const buttons = [...document.querySelectorAll('.billing-btn[data-billing]')];
  if (!buttons.length) return;

  const amounts = document.querySelectorAll('[data-price-monthly][data-price-annual]');
  const notes = document.querySelectorAll('[data-note-monthly][data-note-annual]');

  const applyBilling = (mode) => {
    for (const btn of buttons) {
      btn.setAttribute('aria-pressed', String(btn.dataset.billing === mode));
    }
    for (const el of amounts) {
      el.textContent = mode === 'annual' ? el.dataset.priceAnnual : el.dataset.priceMonthly;
    }
    for (const el of notes) {
      el.textContent = mode === 'annual' ? el.dataset.noteAnnual : el.dataset.noteMonthly;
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
  const modalitySelect = document.getElementById('lead-modality');
  const planSelect = document.getElementById('lead-plan');
  const form = document.getElementById('early-access-form');
  const successBox = document.getElementById('early-access-success');
  const errorBox = document.getElementById('early-access-error');

  if (!modal) return;

  const prepareModalForTrigger = (trigger) => {
    const presetModality = trigger.dataset.modality;
    if (presetModality && modalitySelect) {
      modalitySelect.value = presetModality;
    }
    const presetPlan = trigger.dataset.plan;
    if (presetPlan && planSelect) {
      planSelect.value = presetPlan;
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

// ===== Deferred Accessible Form Validation (validate-input-after-interaction guide) =====
function initEarlyAccessForm() {
  const form = document.getElementById('early-access-form');
  const successBox = document.getElementById('early-access-success');
  const successText = document.getElementById('early-access-success-text');
  const errorBox = document.getElementById('early-access-error');
  const submitBtn = document.getElementById('early-access-submit');
  if (!form || !successBox) return;

  const WEB3FORMS_ENDPOINT = form.getAttribute('action') || 'https://api.web3forms.com/submit';
  const REQUEST_TIMEOUT_MS = 12000;
  const defaultSubmitLabel = submitBtn ? submitBtn.textContent.trim() : 'Enviar solicitud';

  const setErrorBanner = (message) => {
    if (!errorBox) return;
    errorBox.textContent = message || '';
    errorBox.hidden = !message;
  };

  const setSubmitting = (submitting) => {
    if (!submitBtn) return;
    submitBtn.disabled = submitting;
    submitBtn.setAttribute('aria-busy', String(submitting));
    submitBtn.textContent = submitting ? 'Enviando...' : defaultSubmitLabel;
  };

  const supportsUserInvalid = CSS.supports('selector(:user-invalid)');
  const dirtyState = new WeakMap();
  const flagged = new WeakSet();
  const announced = new WeakSet();

  const announcer = document.createElement('div');
  announcer.setAttribute('aria-live', 'polite');
  announcer.classList.add('visually-hidden');
  document.body.append(announcer);

  let announceTimer;
  let announcedField;

  const linkError = (el, shown) => {
    const errorId = el.dataset.error;
    if (!errorId) return;
    const ids = (el.getAttribute('aria-describedby') || '')
      .split(/\s+/)
      .filter((id) => id && id !== errorId);
    if (shown) ids.push(errorId);
    if (ids.length) el.setAttribute('aria-describedby', ids.join(' '));
    else el.removeAttribute('aria-describedby');
  };

  const spokenText = (node) => {
    const copy = node.cloneNode(true);
    copy.querySelectorAll('[aria-hidden="true"]').forEach((n) => n.remove());
    copy
      .querySelectorAll('[role="img"][aria-label]')
      .forEach((n) => n.replaceWith(`${n.getAttribute('aria-label')}: `));
    return copy.textContent.replace(/\s+/g, ' ').trim();
  };

  const announceError = (el) => {
    const errorEl = document.getElementById(el.dataset.error);
    if (!errorEl) return;
    const label = el.labels?.[0] ? `${spokenText(el.labels[0])}: ` : '';
    clearTimeout(announceTimer);
    announcer.textContent = '';
    announcedField = el;
    announceTimer = setTimeout(() => {
      announcer.textContent = label + spokenText(errorEl);
    }, 500);
  };

  const isControlInvalidAfterInteraction = (el) => {
    if (supportsUserInvalid) {
      return el.matches(':user-invalid');
    }
    return el.classList.contains('user-invalid-fallback');
  };

  const syncAria = (el, shouldAnnounce = false) => {
    if (!el.matches?.('input, select, textarea')) return;
    const invalid = isControlInvalidAfterInteraction(el);
    if (invalid) {
      if (shouldAnnounce && !announced.has(el)) {
        announceError(el);
        announced.add(el);
      }
      el.setAttribute('aria-invalid', 'true');
      linkError(el, true);
      flagged.add(el);
    } else if (flagged.has(el) || el.getAttribute('aria-invalid') !== 'true') {
      el.setAttribute('aria-invalid', 'false');
      linkError(el, false);
      flagged.delete(el);
      announced.delete(el);
      if (announcedField === el) {
        clearTimeout(announceTimer);
        announcer.textContent = '';
      }
    }
  };

  const updateFallbackClasses = (el) => {
    const valid = el.validity.valid;
    el.classList.toggle('user-invalid-fallback', !valid);
    el.classList.toggle('user-valid-fallback', valid);
  };

  form.querySelectorAll('input, select, textarea').forEach((el) => {
    el.setAttribute('aria-invalid', 'false');
  });

  form.addEventListener(
    'blur',
    (e) => {
      const el = e.target;
      if (!el.matches?.('input, select, textarea')) return;
      if (!supportsUserInvalid) {
        const state = dirtyState.get(el) || { hasInteracted: false, hasBlurred: false };
        state.hasBlurred = true;
        dirtyState.set(el, state);
        if (state.hasInteracted) updateFallbackClasses(el);
      }
      syncAria(el, true);
    },
    true
  );

  form.addEventListener('input', (e) => {
    const el = e.target;
    if (!el.matches?.('input, select, textarea')) return;
    if (!supportsUserInvalid) {
      const state = dirtyState.get(el) || { hasInteracted: false, hasBlurred: false };
      state.hasInteracted = true;
      dirtyState.set(el, state);
      if (state.hasBlurred) updateFallbackClasses(el);
    }
    if (el.hasAttribute('aria-invalid')) syncAria(el);
  });

  form.addEventListener(
    'change',
    (e) => {
      const el = e.target;
      if (!el.matches?.('input, select, textarea')) return;
      if (!supportsUserInvalid) {
        const state = dirtyState.get(el) || { hasInteracted: false, hasBlurred: false };
        state.hasInteracted = true;
        state.hasBlurred = true;
        dirtyState.set(el, state);
        updateFallbackClasses(el);
      }
      syncAria(el, true);
    },
    true
  );

  form.addEventListener(
    'invalid',
    (e) => {
      const el = e.target;
      if (!supportsUserInvalid) {
        dirtyState.set(el, { hasInteracted: true, hasBlurred: true });
        updateFallbackClasses(el);
      }
      announced.add(el);
      syncAria(el);
    },
    true
  );

  form.addEventListener('reset', () => {
    setTimeout(() => {
      for (const el of form.elements) {
        dirtyState.delete(el);
        el.classList?.remove('user-invalid-fallback', 'user-valid-fallback');
        syncAria(el);
      }
    });
  });

  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    setErrorBanner('');

    if (!form.checkValidity()) {
      const firstInvalid = form.querySelector(':invalid');
      if (firstInvalid) {
        form.querySelectorAll(':invalid').forEach((el) => {
          el.classList.add('user-invalid-fallback');
          announced.add(el);
          syncAria(el);
        });
        firstInvalid.focus();
      }
      return;
    }

    const formData = new FormData(form);
    const data = Object.fromEntries(formData.entries());
    const accessKey = String(data.access_key || '').trim();
    const selectedPlan = data.plan || 'Recetas y Costos (30 días gratis)';

    if (!accessKey || accessKey.startsWith('REPLACE_WITH_')) {
      setErrorBanner(
        'Falta cargar tu access_key de Web3Forms en website/index.html para activar el envío por correo.'
      );
      return;
    }

    const payload = {
      access_key: accessKey,
      from_name: data.from_name || 'Mandil — Web Comercial',
      subject: `Mandil — ${data.business} (${selectedPlan})`,
      botcheck: Boolean(formData.get('botcheck')),
      name: data.name,
      email: data.email,
      Local: data.business,
      WhatsApp: data.whatsapp || 'No informado',
      Plan: selectedPlan,
      Modalidad: data.modality,
    };

    const controller = new AbortController();
    const timeoutId = setTimeout(() => controller.abort(), REQUEST_TIMEOUT_MS);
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

      const result = await response.json().catch(() => ({}));
      if (!response.ok || result.success !== true) {
        throw new Error(result.message || 'No pudimos enviar tu solicitud. Probá nuevamente en unos minutos.');
      }

      form.querySelectorAll('.user-invalid-fallback, .user-valid-fallback').forEach((el) => {
        el.classList.remove('user-invalid-fallback', 'user-valid-fallback');
        syncAria(el);
      });
      form.hidden = true;
      if (successText) {
        successText.textContent = `Gracias, ${data.name}. Recibimos el pedido de "${data.business}" (${data.modality}) para ${selectedPlan}. Te escribiremos a ${data.email} para activar tu cuenta.`;
      }
      successBox.hidden = false;
      successBox.focus();
    } catch (error) {
      const isTimeout = error?.name === 'AbortError';
      setErrorBanner(
        isTimeout
          ? 'La conexión tardó demasiado. Verificá tu internet e intentá de nuevo.'
          : error?.message || 'No pudimos enviar tu solicitud. Intentá nuevamente en unos instantes.'
      );
    } finally {
      clearTimeout(timeoutId);
      setSubmitting(false);
    }
  });
}

// ===== Interactive Margin Impact Simulator =====
function initMarginSimulator() {
  const slider = document.getElementById('cost-increase-slider');
  const output = document.getElementById('cost-increase-output');
  const resultsEl = document.getElementById('sim-results');
  const summaryEl = document.getElementById('sim-alert-text');
  if (!slider || !output || !resultsEl || !summaryEl) return;

  const TARGET_MARGIN = 30;
  const currency = new Intl.NumberFormat('es-AR', {
    style: 'currency',
    currency: 'ARS',
    maximumFractionDigits: 0,
  });
  const pctFormat = new Intl.NumberFormat('es-AR', {
    minimumFractionDigits: 1,
    maximumFractionDigits: 1,
  });

  const sampleProducts = [
    { name: 'Café Latte Doble', baseCost: 1070, salePrice: 4600 },
    { name: 'Hamburguesa Clásica', baseCost: 8500, salePrice: 13900 },
    { name: 'Milanesa Napolitana con fritas', baseCost: 11000, salePrice: 16500 },
  ];

  const render = () => {
    const increasePct = Number(slider.value);
    output.textContent = `+${increasePct} %`;

    let belowTarget = 0;
    const rows = sampleProducts.map((item) => {
      const newCost = Math.round(item.baseCost * (1 + increasePct / 100));
      const marginPct = ((item.salePrice - newCost) / item.salePrice) * 100;

      let pillClass = 'sim-pill--ok';
      let pillLabel = `Margen ${pctFormat.format(marginPct)} %`;

      if (marginPct < 25) {
        belowTarget++;
        pillClass = 'sim-pill--danger';
        pillLabel = `Margen ${pctFormat.format(marginPct)} % · Crítico`;
      } else if (marginPct < TARGET_MARGIN) {
        belowTarget++;
        pillClass = 'sim-pill--warn';
        pillLabel = `Margen ${pctFormat.format(marginPct)} % · Alerta`;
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
      summaryEl.textContent = 'Todos tus productos se mantienen por encima del 30 % de margen objetivo.';
    } else if (belowTarget === 1) {
      summaryEl.textContent = '1 producto quedó debajo del 30 % de margen objetivo.';
    } else {
      summaryEl.textContent = `${belowTarget} productos quedaron debajo del 30 % de margen objetivo.`;
    }
  };

  slider.addEventListener('input', render);
  render();
}

document.addEventListener('DOMContentLoaded', () => {
  initThemeToggle();
  initHeaderScrollHide();
  initNavbar();
  initHeroEmailForm();
  initTabs();
  initBillingToggle();
  initDialogs();
  initEarlyAccessForm();
  initMarginSimulator();
});
