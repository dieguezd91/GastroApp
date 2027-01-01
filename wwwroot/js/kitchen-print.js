// Prints kitchen tickets with the printer of this device. The browser shows its print dialog unless it was started with
// --kiosk-printing. It cannot tell whether the paper came out.
import { printReceiptHtml } from './print-receipt.js';
import { tableName } from './order-ui.js?v=2';

const escape = text => String(text ?? '').replace(/[&<>"']/g, c => `&#${c.charCodeAt(0)};`);

const linesHtml = lines => `<ul>${lines.map(l => `<li><strong>${escape(l.quantity)} × ${escape(l.name)}</strong>${[l.options, l.notes]
    .filter(Boolean).map(t => `<br>${escape(t)}`).join('')}</li>`).join('') || '<li>Nada</li>'}</ul>`;

function ticketHtml(ticket) {
    const time = new Date().toLocaleTimeString('es-AR', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
    return `<section>
        ${ticket.cancelled ? '<p class="cancelled">CANCELADO</p>' : ''}
        <h1>${escape(ticket.number)} · ${escape(tableName(ticket.reference))}</h1>
        <p>${escape([ticket.area, ticket.channel, ticket.takenBy].filter(Boolean).join(' · '))}<br>Impreso ${time}</p>
        ${ticket.addedTo ? `<p class="added">SE AGREGA AL PEDIDO ${escape(ticket.addedTo)}</p>` : ''}
        ${ticket.promised ? `<p><strong>${escape(ticket.promised)}</strong></p>` : ''}
        ${ticket.removed.length ? `<p class="cancelled">QUITAR</p>${linesHtml(ticket.removed)}<p>Queda así:</p>` : ''}
        ${linesHtml(ticket.lines)}
        ${ticket.notes ? `<p><strong>${escape(ticket.notes)}</strong></p>` : ''}
    </section>`;
}

export function printTickets(tickets, paperWidth) {
    return printReceiptHtml(`<!DOCTYPE html><html lang="es-AR"><head><meta charset="utf-8"><title>Comanda</title><style>
        @page { size: ${Number(paperWidth) || 80}mm auto; margin: 0; }
        body { margin: 0; font: 14px/1.35 sans-serif; color: #000; }
        section { padding: 4mm; break-after: page; }
        section:last-child { break-after: auto; }
        h1 { margin: 0; font-size: 22px; }
        p { margin: 4px 0; }
        ul { margin: 8px 0; padding: 8px 0; border-block: 1px dashed #000; list-style: none; }
        li { font-size: 16px; padding-block: 3px; }
        .added { font-size: 18px; font-weight: 800; }
        .cancelled { padding: 4px; border: 3px solid #000; font-size: 22px; font-weight: 800; text-align: center; }
    </style></head><body>${tickets.map(ticketHtml).join('')}</body></html>`);
}
