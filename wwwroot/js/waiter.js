// Page of the waiters (/waiter). The menu stays in memory, so orders can be taken while the connection is down.
import { logoutSession, switchOperatorByPin } from './auth-session.js';
import { OrderQueue, request } from './order-queue.js';
import { $, button, el, linesList } from './order-ui.js';

const RETRY_MS = 5000;
const REFRESH_MS = 60000;
const ERROR_MS = 10000;
const money = value => '$ ' + new Intl.NumberFormat('es-AR', { maximumFractionDigits: 2 }).format(value);
const time = value => new Date(value).toLocaleTimeString('es-AR', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
const plain = text => text.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase();

let menu = null;
let queue = null;
let recent = [];
let draft = null;
let category = null;
let online = null;
let blocked = null; // The server answered but refuses this session: { message, href, action }.
let lastRefresh = 0;
let refreshing = null;

const STATUS = {
    Received: ['En cocina', 'neutral'], InPreparation: ['En preparación', 'info'], Ready: ['Listo', 'ok'],
    Delivered: ['Entregado', 'neutral'], Cancelled: ['Cancelado', 'danger']
};
let readyIds = null; // Orders already known to be ready, so each one is announced once.
let actionError = null;
let errorTimer = 0;

// ---- Draft: one per waiter, kept through reloads ----
const draftKey = () => `mandil.order-draft.${menu.businessId}.${menu.user.id}`;
const emptyDraft = () => ({ reference: '', notes: '', lines: [] });

function loadDraft() {
    try {
        draft = JSON.parse(localStorage.getItem(draftKey())) ?? emptyDraft();
    } catch {
        draft = emptyDraft();
    }
    $('reference').value = draft.reference;
    $('notes').value = draft.notes;
}

function saveDraft() {
    try {
        localStorage.setItem(draftKey(), JSON.stringify(draft));
    } catch {
        // The draft stays in this page; send() warns if the order cannot be stored either.
    }
    renderCart();
}

function addLine(product, options = [], price = product.price) {
    const key = JSON.stringify([product.id, options]);
    const same = draft.lines.find(l => l.key === key && !l.notes);
    if (same) same.quantity = Math.min(99, same.quantity + 1);
    else draft.lines.push({ key, productId: product.id, name: product.name, price, quantity: 1, options, notes: '' });
    saveDraft();
}

// ---- Server ----
function handleStatus(status, body) {
    online = status !== 0;
    if (status === 401) blocked = { message: 'Tu sesión venció. Los pedidos sin enviar siguen en este celular.', href: 'login', action: 'Ingresar' };
    else if (status === 403) blocked = { message: body?.error ?? 'Tu usuario no puede tomar pedidos.' };
    else if (status === 200) blocked = null;
}

function refresh() {
    refreshing ??= doRefresh().finally(() => { refreshing = null; });
    return refreshing;
}

async function refreshOrders() {
    const result = await request('api/orders');
    handleStatus(result.status, result.body);
    if (result.status === 200) receive(result.body);
    render();
}

function receive(orders) {
    recent = orders;
    queue.confirm(orders.map(o => o.clientOrderId));
    const ready = orders.filter(o => o.status === 'Ready').map(o => o.id);
    if (readyIds && ready.some(id => !readyIds.has(id))) navigator.vibrate?.([200, 100, 200]);
    readyIds = new Set(ready);
}

async function act(order, action) {
    const { status, body } = await request(`api/orders/${order.id}/${action}`, {});
    actionError = status === 200 ? null : body?.error ?? 'No pudimos avisar al servidor. Probá de nuevo.';
    clearTimeout(errorTimer);
    errorTimer = setTimeout(() => { actionError = null; render(); }, ERROR_MS);
    await refreshOrders();
}

async function doRefresh() {
    const [menuResult, recentResult] = await Promise.all([request('api/orders/menu'), request('api/orders')]);
    handleStatus(menuResult.status, menuResult.body);
    if (menuResult.status === 401 && !menu) {
        location.replace('login');
        return;
    }
    if (menuResult.status === 200) {
        lastRefresh = Date.now();
        const previous = menu;
        menu = menuResult.body;
        if (previous?.businessId !== menu.businessId) queue = new OrderQueue(menu.businessId);
        if (previous?.businessId !== menu.businessId || previous?.user.id !== menu.user.id) {
            loadDraft();
            readyIds = null;
        }
        renderMenu();
    }
    if (recentResult.status === 200 && queue) receive(recentResult.body);
    render();
}

async function sync() {
    if (!queue) return;
    const { status, sent } = await queue.flush();
    if (status !== null && status !== 422) handleStatus(status);
    if (sent > 0) await refresh();
    render();
}

async function tick() {
    if (!menu || !online || Date.now() - lastRefresh > REFRESH_MS) await refresh();
    else await refreshOrders();
    if (online && !blocked) await sync();
}

// ---- Rendering ----
function render() {
    const pending = queue?.all() ?? [];
    $('connection').textContent = online ? 'Conectado' : 'Sin conexión';
    $('connection').className = `badge badge--${online ? 'ok' : 'danger'}`;
    $('operator').textContent = menu ? `${menu.user.name} · Cambiar` : 'Sin datos';
    $('operator').disabled = !menu;
    $('home').hidden = !menu?.canUseApp;
    $('unsent').hidden = pending.length === 0;
    $('unsent').textContent = `${pending.length} sin enviar`;

    const ready = recent.filter(o => o.status === 'Ready').length;
    $('ready').hidden = ready === 0;
    $('ready').textContent = ready === 1 ? '1 listo' : `${ready} listos`;

    const notice = noticeFor(pending);
    $('notice').hidden = !notice;
    if (notice && $('notice').dataset.text !== notice.message) {
        $('notice').dataset.text = notice.message;
        $('notice').replaceChildren(el('div', { className: 'banner__body' }, notice.message,
            notice.href ? el('a', { href: notice.href, className: 'btn btn--sm' }, notice.action) : null));
    } else if (!notice) {
        delete $('notice').dataset.text;
    }
    $('pending').replaceChildren(...pending.map(pendingCard));
    $('recent').replaceChildren(...(recent.length ? recent.map(recentCard) : [el('li', { className: 'text-secondary' }, 'Todavía no enviaste pedidos.')]));
    if (draft) renderCart();
}

function noticeFor(pending) {
    if (blocked) return blocked;
    if (pending.some(o => o.error)) return { message: 'Hay un pedido que no se pudo registrar. Revisalo en Mis pedidos.' };
    if (pending.some(OrderQueue.needsAnswer)) return { message: 'Hay pedidos sin enviar. Indicá en Mis pedidos si ya le avisaste a cocina.' };
    if (online && actionError) return { message: actionError };
    if (online) return null;
    return menu
        ? { message: 'Sin conexión. Podés seguir cargando: los pedidos quedan en este celular. No cierres esta página.' }
        : { message: 'No pudimos conectar con el servidor. Reintentando…' };
}

function renderMenu() {
    const names = [...new Set(menu.products.map(p => p.category ?? 'Otros'))];
    if (!names.includes(category)) category = null;
    $('categories').replaceChildren(...[null, ...names].map(name => {
        const chip = el('button', { type: 'button', className: 'chip', onclick: () => { category = name; renderMenu(); } }, name ?? 'Todos');
        chip.setAttribute('aria-pressed', String(category === name));
        return chip;
    }));
    renderProducts();
}

function renderProducts() {
    const text = plain($('search').value.trim());
    const found = menu.products.filter(p => (category === null || (p.category ?? 'Otros') === category) && plain(p.name).includes(text));
    $('products').replaceChildren(...(found.length ? found.map(product => el('li', {},
        el('button', { type: 'button', className: 'waiter__product', onclick: () => product.groups.length ? openOptions(product) : addLine(product) },
            el('span', {}, product.name), el('span', { className: 'tnum fw-700' }, money(product.price)))))
        : [el('li', { className: 'text-secondary' }, 'No hay productos para mostrar.')]));
}

function renderCart() {
    const units = draft.lines.reduce((sum, l) => sum + l.quantity, 0);
    const total = draft.lines.reduce((sum, l) => sum + l.quantity * l.price, 0);
    $('cart-bar').hidden = units === 0 || $('panel-new').hidden;
    $('open-cart').textContent = `Ver pedido (${units}) · ${money(total)}`;
    $('cart-title').textContent = `Pedido · ${money(total)}`;
    if (units === 0 && $('cart').open) $('cart').close();
    // Rebuilding the list would take the focus away from the note being written.
    if (document.activeElement?.closest?.('#cart-lines') && document.activeElement.tagName === 'INPUT') return;
    $('cart-lines').replaceChildren(...draft.lines.map(cartLine));
}

function cartLine(line) {
    const change = delta => {
        line.quantity = Math.min(99, line.quantity + delta);
        if (line.quantity < 1) draft.lines.splice(draft.lines.indexOf(line), 1);
        saveDraft();
    };
    const notes = el('input', { className: 'input input--compact', maxLength: 200, value: line.notes, placeholder: 'Aclaración', oninput: e => { line.notes = e.target.value; saveDraft(); } });
    notes.setAttribute('aria-label', `Aclaración para ${line.name}`);
    return el('li', { className: 'card card--compact stack stack--sm' },
        el('div', { className: 'row-between' },
            el('div', {}, el('strong', {}, line.name), optionsText(line.options) && el('p', { className: 'text-sm text-secondary' }, optionsText(line.options))),
            el('div', { className: 'waiter__quantity' },
                button('−', 'btn--icon', () => change(-1), `Quitar uno de ${line.name}`),
                el('span', { className: 'tnum fw-700' }, String(line.quantity)),
                button('+', 'btn--icon', () => change(1), `Agregar uno de ${line.name}`))),
        notes);
}

const optionsText = options => options.map(o => o.option).join(', ');

function pendingCard(order) {
    const answer = told => { queue.save({ ...order, kitchenTold: told }); render(); tick(); };
    const choice = (text, told) => {
        const node = button(text, 'btn--sm', () => answer(told));
        node.setAttribute('aria-pressed', String(order.kitchenTold === told));
        return node;
    };
    return el('li', { className: 'card card--compact stack stack--sm' },
        el('div', { className: 'row-between' }, el('strong', {}, order.reference),
            el('span', { className: `badge badge--${order.error ? 'danger' : 'warn'}` }, order.error ? 'Rechazado' : 'Sin enviar')),
        el('p', { className: 'text-sm text-secondary' }, `${time(order.takenAt)} · ${order.username}`),
        linesList(order.lines.map(l => ({ ...l, options: optionsText(l.options) }))),
        order.notes && el('p', { className: 'text-sm' }, order.notes),
        order.error && el('p', { className: 'text-sm text-danger' }, order.error),
        order.error ? null : el('div', { className: 'stack stack--xs' }, el('p', { className: 'text-sm fw-700' }, '¿Ya le avisaste a cocina?'),
            el('div', { className: 'flex-wrap-gap' }, choice('Sí, ya avisé', true), choice('No, enviar a cocina', false))),
        el('div', { className: 'flex-wrap-gap' },
            order.error ? button('Corregir', 'btn--sm btn--primary', () => edit(order)) : null,
            confirmButton(`discard-${order.id}`, 'Descartar', 'Tocá otra vez para descartar', () => { queue.remove(order.id); render(); })));
}

// The list is rebuilt on every refresh, so the button waiting for the second tap is remembered here.
let asking = null;
function confirmButton(key, text, question, action) {
    return button(asking === key ? question : text, 'btn--sm btn--danger-outline', () => {
        const confirmed = asking === key;
        asking = confirmed ? null : key;
        if (confirmed) action();
        else render();
    });
}

function recentCard(order) {
    const [label, variant] = order.status === 'Received' && order.kitchenAlreadyTold ? ['Avisado a cocina', 'neutral'] : STATUS[order.status];
    const open = order.status !== 'Delivered' && order.status !== 'Cancelled';
    return el('li', { className: 'card card--compact stack stack--sm' },
        el('div', { className: 'row-between' }, el('strong', {}, `${order.number} · ${order.reference}`),
            el('span', { className: `badge badge--${variant}` }, label)),
        el('div', { className: 'row-between' }, el('p', { className: 'text-sm text-secondary' }, `${time(order.takenAt)} · ${order.takenBy}`),
            el('span', { className: 'tnum fw-700' }, money(order.total))),
        linesList(order.lines),
        order.notes && el('p', { className: 'text-sm' }, order.notes),
        order.reviewReason && el('p', { className: 'text-sm text-danger' }, order.reviewReason),
        open ? el('div', { className: 'flex-wrap-gap' },
            button('Entregado', `btn--sm ${order.status === 'Ready' ? 'btn--primary' : ''}`, () => act(order, 'deliver'), `Marcar entregado el pedido ${order.number}`),
            confirmButton(`cancel-${order.id}`, 'Cancelar pedido', 'Tocá otra vez para cancelar', () => act(order, 'cancel'))) : null);
}

// ---- Actions ----
function showTab(name) {
    for (const tab of ['new', 'sent']) {
        $(`panel-${tab}`).hidden = tab !== name;
        $(`tab-${tab}`).setAttribute('aria-selected', String(tab === name));
    }
    if (draft) renderCart();
}

function showError(id, message) {
    $(id).hidden = !message;
    $(id).textContent = message ?? '';
}

function edit(order) {
    if (draft.lines.length) {
        showTab('new');
        $('notice').hidden = false;
        $('notice').dataset.text = '';
        $('notice').replaceChildren('Enviá o vaciá el pedido que estás cargando antes de corregir otro.');
        return;
    }
    draft = { reference: order.reference, notes: order.notes, lines: order.lines };
    $('reference').value = draft.reference;
    $('notes').value = draft.notes;
    queue.remove(order.id);
    saveDraft();
    showTab('new');
    render();
    $('cart').showModal();
}

function send() {
    const reference = $('reference').value.trim();
    if (!reference) {
        $('cart').close();
        $('reference').focus();
        $('reference').setAttribute('aria-invalid', 'true');
        return;
    }
    // The id is created once per order: however many times it is sent, the server stores it once.
    const order = {
        id: newId(), businessId: menu.businessId, branchId: menu.branchId, userId: menu.user.id, username: menu.user.name,
        reference, notes: draft.notes.trim(), lines: draft.lines, takenAt: Date.now(), kitchenTold: null, error: null
    };
    const stored = queue.save(order);
    draft = emptyDraft();
    $('reference').value = '';
    $('notes').value = '';
    $('cart').close();
    saveDraft();
    showTab('sent');
    render();
    if (!stored) {
        $('notice').hidden = false;
        $('notice').replaceChildren('El celular no tiene espacio para guardar el pedido. No cierres esta página hasta que se envíe.');
    }
    sync();
}

// crypto.randomUUID only exists over HTTPS; the test server of a local network may not have it.
function newId() {
    if (crypto.randomUUID) return crypto.randomUUID();
    const bytes = crypto.getRandomValues(new Uint8Array(16));
    bytes[6] = (bytes[6] & 15) | 64;
    bytes[8] = (bytes[8] & 63) | 128;
    const hex = [...bytes].map(b => b.toString(16).padStart(2, '0')).join('');
    return hex.replace(/^(.{8})(.{4})(.{4})(.{4})/, '$1-$2-$3-$4-');
}

function openOptions(product) {
    $('options-title').textContent = product.name;
    showError('options-error', null);
    $('options-groups').replaceChildren(...product.groups.map((group, g) => el('fieldset', { className: 'waiter__group' },
        el('legend', { className: 'field__label' }, group.name, group.required ? ' (obligatorio)' : ''),
        ...group.options.map((option, o) => el('label', { className: 'check-field' },
            el('input', { type: group.multiple ? 'checkbox' : 'radio', name: `group-${g}`, value: String(o) }),
            el('span', {}, option.name, option.delta ? ` (${option.delta > 0 ? '+' : ''}${money(option.delta)})` : ''))))));
    $('options-form').onsubmit = event => {
        event.preventDefault();
        const data = new FormData($('options-form'));
        const chosen = [];
        let price = product.price;
        for (const [g, group] of product.groups.entries()) {
            const picked = data.getAll(`group-${g}`).map(o => group.options[Number(o)]);
            if (group.required && picked.length === 0) return showError('options-error', `Elegí una opción en «${group.name}».`);
            if (group.multiple && group.max > 0 && picked.length > group.max) return showError('options-error', `Podés elegir hasta ${group.max} en «${group.name}».`);
            for (const option of picked) {
                chosen.push({ group: group.name, option: option.name });
                price += option.delta;
            }
        }
        addLine(product, chosen, Math.max(0, price));
        $('options').close();
    };
    $('options').showModal();
}

function openPin() {
    const none = menu.operators.length === 0;
    $('pin-empty').hidden = !none;
    $('pin-submit').disabled = none;
    $('pin-user').replaceChildren(...menu.operators.map(o => el('option', { value: String(o.id) }, o.name)));
    const other = menu.operators.find(o => o.id !== menu.user.id);
    if (other) $('pin-user').value = String(other.id);
    $('pin-code').value = '';
    showError('pin-error', null);
    $('pin').showModal();
    if (!none) $('pin-code').focus();
}

async function submitPin(event) {
    event.preventDefault();
    $('pin-submit').disabled = true;
    try {
        const result = await switchOperatorByPin($('pin-user').value, $('pin-code').value);
        if (!result.ok) return showError('pin-error', result.error);
        $('pin').close();
        // A refresh already in flight belongs to the previous waiter.
        await refreshing;
        await refresh();
    } catch {
        showError('pin-error', 'Para cambiar de mozo hace falta conexión.');
    } finally {
        $('pin-code').value = '';
        $('pin-submit').disabled = false;
    }
}

async function logout() {
    await logoutSession();
    location.assign('login');
}

function start() {
    document.querySelectorAll('[data-close]').forEach(b => b.addEventListener('click', () => b.closest('dialog').close()));
    $('tab-new').onclick = () => showTab('new');
    $('tab-sent').onclick = () => showTab('sent');
    $('search').oninput = () => menu && renderProducts();
    $('reference').oninput = e => { e.target.removeAttribute('aria-invalid'); if (draft) { draft.reference = e.target.value; saveDraft(); } };
    $('notes').oninput = e => { draft.notes = e.target.value; saveDraft(); };
    $('open-cart').onclick = () => { showError('cart-error', null); $('cart').showModal(); };
    $('send').onclick = send;
    $('operator').onclick = openPin;
    $('pin-form').onsubmit = submitPin;
    $('logout').onclick = logout;
    addEventListener('online', tick);
    addEventListener('offline', () => { online = false; render(); });
    document.addEventListener('visibilitychange', () => { if (!document.hidden) tick(); });
    addEventListener('storage', render);
    addEventListener('beforeunload', event => { if (!online && queue?.all().length) event.preventDefault(); });
    navigator.storage?.persist?.();
    setInterval(tick, RETRY_MS);
    tick();
}

start();
