// Page of the waiters (/waiter). The menu stays in memory, so orders can be taken while the connection is down.
import { logoutSession, switchOperatorByPin } from './auth-session.js';
import { OrderQueue, request } from './order-queue.js';
import { $, button, el, linesList, tableName } from './order-ui.js?v=2';

const RETRY_MS = 5000;
const REFRESH_MS = 60000;
const ERROR_MS = 10000;
const SENT_MS = 8000;
const money = value => '$ ' + new Intl.NumberFormat('es-AR', { maximumFractionDigits: 2 }).format(value);
const time = value => new Date(value).toLocaleTimeString('es-AR', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
const plain = text => text.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase();

let menu = null;
let queue = null;
let recent = [];
let salon = { sectors: [], accounts: [] }; // The last one received: during an outage it may be out of date.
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
let pickingTable = true; // Once the table is chosen the tables make room for the products.
let lastSent = null; // { id, name }: the order whose result is being shown.
let sentTimer = 0;
let wantedTable = new URLSearchParams(location.search).get('mesa'); // The dining room asked for this table.

// ---- Draft: one per waiter, kept through reloads ----
const draftKey = () => `mandil.order-draft.${menu.businessId}.${menu.user.id}`;
const emptyDraft = () => ({ reference: '', guests: '', notes: '', lines: [] });

function loadDraft() {
    try {
        draft = JSON.parse(localStorage.getItem(draftKey())) ?? emptyDraft();
    } catch {
        draft = emptyDraft();
    }
    openWantedTable();
    pickingTable = !draft.reference;
    showDraft();
}

function openWantedTable() {
    if (!wantedTable) return;
    const table = wantedTable;
    wantedTable = null;
    history.replaceState(null, '', location.pathname);
    $('home').href = 'salon';
    $('home').textContent = 'Salón';
    if (draft.lines.length && draft.reference && keyOf(draft.reference) !== keyOf(table)) {
        showNote(`Tenés un pedido sin enviar de ${tableName(draft.reference)}. Envialo o vacialo antes de cargar ${tableName(table)}.`, 'warn');
        return;
    }
    if (keyOf(draft.reference) !== keyOf(table)) Object.assign(draft, { reference: table, guests: '' });
}

function showDraft() {
    $('reference').value = draft.reference;
    $('guests').value = draft.guests ?? '';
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
    if (draft.reference.trim()) setPicking(false);
    hideNote();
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
    const [result, salonResult] = await Promise.all([request('api/orders'), request('api/salon')]);
    handleStatus(result.status, result.body);
    if (result.status === 200) receive(result.body);
    if (salonResult.status === 200) salon = salonResult.body;
    render();
}

function receive(orders) {
    recent = orders;
    queue.confirm(orders.map(o => o.clientOrderId));
    const ready = orders.filter(o => o.status === 'Ready').map(o => o.id);
    if (readyIds && ready.some(id => !readyIds.has(id))) navigator.vibrate?.([200, 100, 200]);
    readyIds = new Set(ready);
}

async function act(path, data = {}) {
    const { status, body } = await request(path, data);
    actionError = status === 200 ? null : body?.error ?? 'No pudimos avisar al servidor. Probá de nuevo.';
    clearTimeout(errorTimer);
    errorTimer = setTimeout(() => { actionError = null; render(); }, ERROR_MS);
    await refreshOrders();
}

async function doRefresh() {
    const [menuResult, recentResult, salonResult] = await Promise.all([request('api/orders/menu'), request('api/orders'), request('api/salon')]);
    if (salonResult.status === 200) salon = salonResult.body;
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
    $('accounts').replaceChildren(...(salon.accounts.length ? salon.accounts.map(accountCard) : [el('li', { className: 'text-secondary' }, 'No hay cuentas abiertas.')]));
    renderSent(pending);
    if (draft) {
        renderTables();
        renderCart();
    }
}

// ---- What happened with the order just sent, without leaving the page where the next one is loaded ----
function showNote(text, variant) {
    $('sent-note').hidden = false;
    $('sent-note').className = `banner banner--${variant}`;
    $('sent-note').textContent = text;
}

function hideNote() {
    lastSent = null;
    clearTimeout(sentTimer);
    $('sent-note').hidden = true;
}

function renderSent(pending) {
    if (!lastSent) return;
    if (pending.some(o => o.id === lastSent.id)) {
        showNote(online ? `Enviando el pedido de ${lastSent.name}…` : `El pedido de ${lastSent.name} quedó guardado y se envía cuando vuelva la conexión.`, online ? 'info' : 'warn');
        return;
    }
    showNote(`Pedido de ${lastSent.name} enviado.`, 'ok');
    lastSent = null;
    sentTimer = setTimeout(hideNote, SENT_MS);
}

// ---- Tables: several waiters share them, so everybody sees every account ----
const keyOf = name => name.trim().toUpperCase();
const accountOf = name => salon.accounts.find(a => keyOf(a.name) === keyOf(name));

function renderTables() {
    const chosen = keyOf(draft.reference);
    $('tables').replaceChildren(...salon.sectors.map(sector => el('div', { className: 'stack stack--xs' },
        el('p', { className: 'text-xs fw-700 text-muted' }, sector.name),
        el('div', { className: 'flex-wrap-gap' }, ...sector.tables.map(table => {
            const account = accountOf(table);
            const node = button(table, `waiter__table ${account ? 'waiter__table--open' : ''}`, () => chooseTable(table), `Mesa ${table}, ${account ? 'ocupada' : 'libre'}`);
            node.setAttribute('aria-pressed', String(keyOf(table) === chosen));
            return node;
        })))));
    $('tables').hidden = !pickingTable;
    $('reference-field').hidden = !pickingTable;
    $('table-chosen').hidden = pickingTable;
    $('table-chosen').replaceChildren(el('strong', {}, tableName(draft.reference)), el('span', {}, 'Cambiar'));
    const account = chosen && accountOf(chosen);
    $('guests-field').hidden = Boolean(account);
    $('account-hint').hidden = !account;
    $('account-hint').textContent = account ? `Se suma a la cuenta de ${account.waiter}: ${money(account.total)}.` : '';
}

function setPicking(value) {
    pickingTable = value;
    renderTables();
}

function chooseTable(name) {
    draft.reference = keyOf(draft.reference) === keyOf(name) ? '' : name;
    draft.guests = '';
    showDraft();
    $('reference').removeAttribute('aria-invalid');
    hideNote();
    saveDraft();
    setPicking(!draft.reference);
}

function accountCard(account) {
    return el('li', { className: 'card card--compact stack stack--sm' },
        el('div', { className: 'row-between' }, el('strong', {}, tableName(account.name)),
            el('span', { className: 'tnum fw-700' }, money(account.total))),
        el('p', { className: 'text-sm text-secondary' }, `${account.waiter} · desde las ${time(account.openedAt)}${account.guests ? ` · ${account.guests} comensales` : ''}`),
        linesList(account.lines),
        !account.settled
            ? account.due < account.total && el('p', { className: 'text-sm' }, `Falta cobrar ${money(account.due)}`)
            : el('p', { className: 'text-sm' }, account.total > 0 ? 'Cobrada. Cerrala cuando se libere la mesa.' : 'Sin consumos.'),
        el('div', { className: 'flex-wrap-gap' },
            button('Agregar pedido', 'btn--sm btn--primary', () => { if (keyOf(draft.reference) !== keyOf(account.name)) chooseTable(account.name); else setPicking(false); showTab('new'); }, `Agregar un pedido a ${account.name}`),
            button('Cambiar de mesa', 'btn--sm', () => openMove(account), `Cambiar de mesa a ${account.name}`),
            account.settled ? confirmButton(`close-${account.id}`, 'Cerrar mesa', 'Tocá otra vez para cerrar', () => act(`api/accounts/${account.id}/close`)) : null));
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
        el('div', { className: 'row-between' }, el('strong', {}, tableName(order.reference)),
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
        el('div', { className: 'row-between' }, el('strong', {}, `${tableName(order.reference)} · pedido ${order.number}`),
            el('span', { className: `badge badge--${variant}` }, label)),
        el('div', { className: 'row-between' }, el('p', { className: 'text-sm text-secondary' }, `${time(order.takenAt)} · ${order.takenBy}`),
            el('span', { className: 'tnum fw-700' }, money(order.total))),
        linesList(order.lines),
        order.notes && el('p', { className: 'text-sm' }, order.notes),
        order.withoutAccount && el('p', { className: 'text-sm text-danger' }, 'La mesa ya estaba cerrada: avisá en la caja para que lo cobren.'),
        order.reviewReason && el('p', { className: 'text-sm text-danger' }, order.reviewReason),
        open ? el('div', { className: 'flex-wrap-gap' },
            button('Entregado', `btn--sm ${order.status === 'Ready' ? 'btn--primary' : ''}`, () => act(`api/orders/${order.id}/deliver`), `Marcar entregado el pedido ${order.number}`),
            button('Quitar un producto', 'btn--sm', () => openRemove(order), `Quitar un producto del pedido ${order.number}`),
            confirmButton(`cancel-${order.id}`, 'Cancelar pedido', 'Tocá otra vez para cancelar', () => act(`api/orders/${order.id}/cancel`))) : null);
}

// ---- Actions ----
function showTab(name) {
    for (const tab of ['new', 'accounts', 'sent']) {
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
    draft = { reference: order.reference, guests: order.guests ?? '', notes: order.notes, lines: order.lines };
    pickingTable = false;
    showDraft();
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
        setPicking(true);
        scrollTo(0, 0);
        $('reference').focus();
        $('reference').setAttribute('aria-invalid', 'true');
        return;
    }
    // The id is created once per order: however many times it is sent, the server stores it once.
    const order = {
        id: newId(), businessId: menu.businessId, branchId: menu.branchId, userId: menu.user.id, username: menu.user.name,
        reference, accountId: accountOf(reference)?.id ?? null, guests: Math.trunc(Number(draft.guests)) || null, notes: draft.notes.trim(), lines: draft.lines, takenAt: Date.now(), kitchenTold: null, error: null
    };
    const stored = queue.save(order);
    clearTimeout(sentTimer);
    lastSent = { id: order.id, name: tableName(reference) };
    draft = emptyDraft();
    pickingTable = true;
    $('search').value = '';
    renderProducts();
    showDraft();
    $('cart').close();
    saveDraft();
    showTab('new');
    scrollTo(0, 0);
    render();
    if (!stored) {
        $('notice').hidden = false;
        $('notice').replaceChildren('El celular no tiene espacio para guardar el pedido. No cierres esta página hasta que se envíe.');
    }
    sync();
}

function openRemove(order) {
    $('remove-title').textContent = `Quitar del pedido ${order.number}`;
    $('remove-line').replaceChildren(...order.lines.map(l => el('option', { value: String(l.id) }, `${l.quantity} × ${l.name}${l.options ? ` (${l.options})` : ''}`)));
    const chosen = () => order.lines.find(l => String(l.id) === $('remove-line').value);
    $('remove-line').onchange = () => { $('remove-quantity').max = chosen().quantity; $('remove-quantity').value = 1; };
    $('remove-line').onchange();
    $('remove-form').onsubmit = event => {
        event.preventDefault();
        $('remove').close();
        act(`api/orders/${order.id}/remove`, { lineId: chosen().id, quantity: Number($('remove-quantity').value), reason: $('remove-reason').value });
    };
    $('remove').showModal();
}

function openMove(account) {
    $('move-title').textContent = `Cambiar de mesa a ${tableName(account.name)}`;
    $('move-name').value = '';
    const free = salon.sectors.flatMap(s => s.tables).filter(t => !accountOf(t));
    $('move-tables').replaceChildren(...free.map(t => button(t, 'btn--sm', () => { $('move-name').value = t; }, `Mesa ${t}`)));
    $('move-form').onsubmit = event => {
        event.preventDefault();
        const name = $('move-name').value.trim();
        if (!name) return;
        $('move').close();
        // The order being written goes to the same people.
        if (keyOf(draft.reference) === keyOf(account.name)) { draft.reference = name; showDraft(); saveDraft(); renderTables(); }
        act(`api/accounts/${account.id}/move`, { name });
    };
    $('move').showModal();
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
    $('tab-accounts').onclick = () => showTab('accounts');
    $('tab-sent').onclick = () => showTab('sent');
    $('search').oninput = () => menu && renderProducts();
    $('reference').oninput = e => { e.target.removeAttribute('aria-invalid'); if (draft) { draft.reference = e.target.value; saveDraft(); renderTables(); } };
    $('table-chosen').onclick = () => setPicking(true);
    $('guests').oninput = e => { if (draft) { draft.guests = e.target.value; saveDraft(); } };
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
