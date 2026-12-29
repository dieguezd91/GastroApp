// Orders that the server has not confirmed yet. Each one has its own localStorage key, so two tabs of the same phone
// never overwrite each other. An order leaves the phone only when the server confirms it or the waiter discards it.
const PREFIX = 'mandil.order.';
const TIMEOUT_MS = 10000;
/** After this time the waiter may have told the kitchen by word, so the order is not sent until they answer. */
export const ASK_AFTER_MS = 2 * 60 * 1000;

/** Result: { status, body }. Status 0 means that the server did not answer, so the request can be repeated. */
export async function request(path, payload) {
    const abort = new AbortController();
    const timer = setTimeout(() => abort.abort(), TIMEOUT_MS);
    try {
        const response = await fetch(path, {
            method: payload ? 'POST' : 'GET',
            credentials: 'same-origin',
            cache: 'no-store',
            headers: { 'Content-Type': 'application/json', 'X-GastroApp-Request': '1' },
            body: payload && JSON.stringify(payload),
            signal: abort.signal
        });
        // A captive portal can answer 200 with its own page: without JSON it is not our server.
        const body = await response.json();
        return { status: response.status >= 500 ? 0 : response.status, body };
    } catch {
        return { status: 0, body: null };
    } finally {
        clearTimeout(timer);
    }
}

export class OrderQueue {
    #sending = false;
    #unsaved = new Map();

    constructor(businessId) {
        this.businessId = businessId;
    }

    all() {
        const orders = new Map(this.#unsaved);
        for (let i = 0; i < localStorage.length; i++) {
            const key = localStorage.key(i);
            if (!key.startsWith(PREFIX)) continue;
            try {
                const order = JSON.parse(localStorage.getItem(key));
                orders.set(order.id, order);
            } catch {
                // Not an order of this page.
            }
        }
        return [...orders.values()].filter(o => o.businessId === this.businessId).sort((a, b) => a.takenAt - b.takenAt);
    }

    /** False when the phone could not store it: the order is only in this page. */
    save(order) {
        try {
            localStorage.setItem(PREFIX + order.id, JSON.stringify(order));
            this.#unsaved.delete(order.id);
            return true;
        } catch {
            this.#unsaved.set(order.id, order);
            return false;
        }
    }

    remove(id) {
        localStorage.removeItem(PREFIX + id);
        this.#unsaved.delete(id);
    }

    /** Drops the orders whose confirmation was lost: the server already has them. */
    confirm(receivedIds) {
        const received = new Set(receivedIds);
        this.all().filter(o => received.has(o.id)).forEach(o => this.remove(o.id));
    }

    static needsAnswer(order) {
        return !order.error && order.kitchenTold === null && Date.now() - order.takenAt > ASK_AFTER_MS;
    }

    /** Sends what can be sent, oldest first. Returns { status, sent }; stops at the first order without an answer. */
    async flush() {
        const result = { status: null, sent: 0 };
        if (this.#sending) return result;
        this.#sending = true;
        try {
            const skipped = new Set();
            for (;;) {
                const order = this.all().find(o => !skipped.has(o.id) && !o.error && !OrderQueue.needsAnswer(o));
                if (!order) return result;
                skipped.add(order.id);
                const { status, body } = await request('api/orders', {
                    clientOrderId: order.id,
                    reference: order.reference,
                    notes: order.notes,
                    takenByUserId: order.userId,
                    branchId: order.branchId,
                    accountId: order.accountId ?? null,
                    guests: order.guests ?? null,
                    ageSeconds: Math.max(0, Math.round((Date.now() - order.takenAt) / 1000)),
                    kitchenAlreadyTold: order.kitchenTold === true,
                    lines: order.lines.map(l => ({ productId: l.productId, quantity: l.quantity, notes: l.notes, options: l.options }))
                });
                result.status = status;
                if (status === 200 && body.clientOrderId === order.id) {
                    this.remove(order.id);
                    result.sent++;
                } else if (status === 422) {
                    this.save({ ...order, error: body.error });
                } else {
                    if (status === 200) result.status = 0;
                    return result;
                }
            }
        } finally {
            this.#sending = false;
        }
    }
}
