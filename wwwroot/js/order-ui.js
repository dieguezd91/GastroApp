// Small DOM helpers shared by the order pages (/waiter and /kitchen).
export const $ = id => document.getElementById(id);

// How people call it: tables are usually named with just a number.
export const tableName = name => /^\d+$/.test(name) ? `Mesa ${name}` : name;

export function el(tag, props = {}, ...children) {
    const node = Object.assign(document.createElement(tag), props);
    node.append(...children.filter(c => c || c === 0));
    return node;
}

export function button(text, className, onclick, label) {
    const node = el('button', { type: 'button', className: `btn ${className}`, onclick }, text);
    if (label) node.setAttribute('aria-label', label);
    return node;
}

export function linesList(lines, className = 'text-sm') {
    return el('ul', { className: `waiter__items ${className}` }, ...lines.map(l => el('li', {},
        `${l.quantity} × ${l.name}`, l.options ? ` (${l.options})` : '', l.notes ? ` · ${l.notes}` : '')));
}
