// Kitchen screen (/kitchen). It asks the server every few seconds instead of keeping a connection open, so a screen that
// nobody touches recovers on its own after an outage.
import { logoutSession } from './auth-session.js';
import { request } from './order-queue.js';
import { printTickets } from './kitchen-print.js';
import { $, button, el, linesList, tableName } from './order-ui.js?v=2';

const POLL_MS = 3000;
const LATE_MINUTES = 15;
const ERROR_MS = 10000;
const AREA_KEY = 'mandil.kitchen-area';
const PRINT_KEY = 'mandil.kitchen-printed'; // Exists while this device prints: the tickets that already went out.

let board = null;
let area = localStorage.getItem(AREA_KEY);
let known = null; // Tickets already on the screen, to announce only the new ones.
let failure = null;
let actionError = null;
let errorTimer = 0;
let audio = null;
let loading = false;
let version = 0; // Changes with every action, so an answer asked for before it is discarded.

const keyOf = t => `${t.orderId}|${t.area}`;
const visible = () => (board?.tickets ?? []).filter(t => !area || t.area === area);

async function load() {
    if (loading) return;
    loading = true;
    const asked = version;
    const { status, body } = await request('api/kitchen');
    loading = false;
    if (asked !== version) return load();
    if (status === 401) return location.replace('login');
    failure = status === 200 ? null
        : status === 0 ? 'Sin conexión: no están llegando los pedidos nuevos. Reintentando…'
        : body?.error ?? 'No pudimos cargar los pedidos.';
    if (status === 200) {
        board = body;
        if (area && !board.areas.includes(area)) area = null;
        announce();
        printNew();
    }
    render();
}

// ---- Printing: each new ticket and each change once, even if the page is reloaded ----
// A ticket is new until this device prints it, even if another screen already started it.
const printKey = t => `${keyOf(t)}|${t.cancelled}${t.cancelled || !t.removedUnits ? '' : `|${t.removedUnits}`}`;
const printable = () => visible().filter(t => t.cancelled ? t.status !== 'CancellationSeen' : t.lines.length > 0 || t.removed.length > 0);
const isPrinting = () => localStorage.getItem(PRINT_KEY) !== null;

function printNew() {
    if (!isPrinting()) return;
    const printed = new Set(JSON.parse(localStorage.getItem(PRINT_KEY)));
    const pending = printable().filter(t => !printed.has(printKey(t)));
    if (pending.length === 0) return;
    const current = new Set(board.tickets.map(printKey));
    localStorage.setItem(PRINT_KEY, JSON.stringify([...printed].filter(k => current.has(k)).concat(pending.map(printKey))));
    printTickets(pending, board.paperWidth);
}

function togglePrinting() {
    // What is already on the screen was seen: only what arrives from now on is printed.
    if (isPrinting()) localStorage.removeItem(PRINT_KEY);
    else localStorage.setItem(PRINT_KEY, JSON.stringify(printable().map(printKey)));
    render();
}

function announce() {
    // A ticket that was cancelled or lost products is announced again: whoever is preparing it has to stop.
    const current = visible().filter(t => t.cancelled || t.removed.length > 0 || t.status === 'Received').map(printKey);
    if (known && current.some(key => !known.has(key))) beep();
    known = new Set(current);
}

function beep() {
    if (audio?.state !== 'running') return;
    for (const [i, frequency] of [880, 1175].entries()) {
        const tone = audio.createOscillator();
        const volume = audio.createGain();
        tone.frequency.value = frequency;
        volume.gain.value = 0.3;
        tone.connect(volume).connect(audio.destination);
        tone.start(audio.currentTime + i * 0.22);
        tone.stop(audio.currentTime + i * 0.22 + 0.18);
    }
}

// Browsers only allow sound after somebody touches the page.
async function enableSound() {
    audio ??= new AudioContext();
    await audio.resume();
    beep();
    render();
}

async function mark(ticket, status) {
    version++;
    const { status: code, body } = await request('api/kitchen', { orderId: ticket.orderId, area: ticket.area, status, removed: ticket.removedUnits });
    version++;
    actionError = code === 200 ? null : body?.error ?? 'No se guardó el cambio. Probá de nuevo.';
    clearTimeout(errorTimer);
    errorTimer = setTimeout(() => { actionError = null; render(); }, ERROR_MS);
    if (code === 200) {
        if (status === CANCELLATION_SEEN && !ticket.cancelled) ticket.removed = [];
        else ticket.status = STATUS_NAMES[status];
    }
    render();
    load();
}

const RECEIVED = 0, IN_PREPARATION = 1, READY = 2, CANCELLATION_SEEN = 3;
const STATUS_NAMES = ['Received', 'InPreparation', 'Ready', 'CancellationSeen'];

function render() {
    $('connection').textContent = failure ? 'Sin conexión' : 'Conectado';
    $('connection').className = `badge badge--${failure ? 'danger' : 'ok'}`;
    $('printing').textContent = isPrinting() ? 'Imprimiendo comandas' : 'Imprimir comandas';
    $('printing').setAttribute('aria-pressed', String(isPrinting()));
    $('printing').disabled = !board;
    $('sound').hidden = audio?.state === 'running';
    const message = failure ?? actionError;
    $('notice').hidden = !message;
    if ($('notice').textContent !== (message ?? '')) $('notice').textContent = message ?? '';
    if (!board) return;

    const count = name => board.tickets.filter(t => (t.cancelled || t.removed.length > 0 || t.status !== 'Ready') && t.status !== 'CancellationSeen' && (!name || t.area === name)).length;
    $('areas').hidden = board.areas.length < 2;
    $('areas').replaceChildren(...[null, ...board.areas].map(name => {
        const chip = el('button', { type: 'button', className: 'chip', onclick: () => choose(name) }, `${name ?? 'Todas'} (${count(name)})`);
        chip.setAttribute('aria-pressed', String(area === name));
        return chip;
    }));

    const tickets = visible().filter(t => t.status !== 'CancellationSeen' && (t.lines.length > 0 || t.removed.length > 0));
    const needsWork = t => t.cancelled || t.removed.length > 0 || t.status !== 'Ready';
    const active = tickets.filter(needsWork);
    const ready = tickets.filter(t => !needsWork(t));
    $('active').replaceChildren(...active.map(card));
    $('empty').hidden = active.length > 0;
    $('ready-section').hidden = ready.length === 0;
    $('ready').replaceChildren(...ready.map(readyCard));
}

function choose(name) {
    area = name;
    if (name) localStorage.setItem(AREA_KEY, name);
    else localStorage.removeItem(AREA_KEY);
    known = null;
    announce();
    if (isPrinting()) localStorage.setItem(PRINT_KEY, JSON.stringify(printable().map(printKey)));
    render();
}

function head(ticket) {
    const minutes = Math.floor(ticket.waitingSeconds / 60);
    const late = !ticket.cancelled && ticket.status !== 'Ready' && minutes >= LATE_MINUTES;
    return [
        el('div', { className: 'row-between' }, el('strong', { className: 'kitchen__number' }, `${ticket.number} · ${tableName(ticket.reference)}`),
            el('span', { className: `badge badge--${late ? 'danger' : 'neutral'} tnum` }, `${minutes} min`)),
        el('p', { className: 'text-sm text-secondary' }, [area ? null : ticket.area, ticket.channel, ticket.takenBy].filter(Boolean).join(' · ')),
        ticket.addedTo && el('p', { className: 'fw-700' }, `Se agrega al pedido ${ticket.addedTo}`),
        ticket.promised && el('p', { className: 'fw-700' }, ticket.promised)
    ];
}

function card(ticket) {
    const started = ticket.status === 'InPreparation';
    const name = `el pedido ${ticket.number}`;
    return el('li', { className: `card card--compact stack stack--sm kitchen__ticket${ticket.cancelled ? ' kitchen__ticket--cancelled' : started ? ' kitchen__ticket--started' : ''}` },
        ...head(ticket),
        ticket.cancelled && el('p', { className: 'kitchen__cancelled' }, ticket.status === 'Ready' ? 'CANCELADO: no lo entregues' : 'CANCELADO: no lo prepares'),
        ticket.removed.length > 0 && el('div', { className: 'kitchen__cancelled' }, 'QUITAR del pedido', linesList(ticket.removed, 'kitchen__lines')),
        linesList(ticket.lines, 'kitchen__lines'),
        ticket.notes && el('p', { className: 'fw-700' }, ticket.notes),
        ticket.cancelled || ticket.removed.length > 0
            ? button('Enterado', 'btn--block', () => mark(ticket, CANCELLATION_SEEN), `Ya vi el cambio en ${name}`)
            : started ? button('Listo', 'btn--primary btn--block', () => mark(ticket, READY), `Marcar listo ${name}`)
            : button('Empezar', 'btn--block', () => mark(ticket, IN_PREPARATION), `Empezar ${name}`),
        button('Imprimir', 'btn--sm btn--ghost', () => printTickets([ticket], board.paperWidth), `Imprimir ${name}`));
}

function readyCard(ticket) {
    return el('li', { className: 'card card--compact stack stack--sm' }, ...head(ticket), linesList(ticket.lines),
        button('Volver a preparación', 'btn--sm', () => mark(ticket, IN_PREPARATION), `Volver a preparación el pedido ${ticket.number}`));
}

// Keeps the screen on; the browser releases it every time the page is hidden.
const keepAwake = () => navigator.wakeLock?.request('screen').catch(() => { });

$('printing').onclick = togglePrinting;
$('sound').onclick = enableSound;
$('logout').onclick = async () => { await logoutSession(); location.assign('login'); };
document.addEventListener('visibilitychange', () => { if (!document.hidden) { keepAwake(); load(); } });
addEventListener('online', load);
keepAwake();
setInterval(load, POLL_MS);
load();
