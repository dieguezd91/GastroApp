/**
 * Single ARS currency formatter for es-AR (0 decimals).
 * Guarantees a non-breaking space (\u00A0) between "$" and the amount.
 */

export const NBSP = '\u00A0';

const arsNumberFormatter = new Intl.NumberFormat('es-AR', {
  maximumFractionDigits: 0,
  minimumFractionDigits: 0,
});

/**
 * Formats an integer ARS amount as "$ 6.900" using a non-breaking space.
 */
export function formatARS(amount) {
  return `$${NBSP}${arsNumberFormatter.format(amount)}`;
}

/**
 * HTML "$ 6.900" that never wraps between the sign and the amount.
 */
export function formatARSHtml(amount) {
  return `<span class="nowrap">${formatARS(amount)}</span>`;
}
