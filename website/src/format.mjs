/**
 * Single ARS currency and tax-label formatter for es-AR (0 decimals).
 * Guarantees a non-breaking space (\u00A0) between "$" and the amount,
 * and prevents line breaks inside "+ IVA".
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
 * Plain-text "+ IVA" with non-breaking space.
 */
export const PLUS_IVA_TEXT = `+${NBSP}IVA`;

/**
 * HTML-safe "+ IVA" wrapped in .nowrap so it never splits across lines.
 */
export function plusIvaHtml() {
  return `<span class="nowrap">${PLUS_IVA_TEXT}</span>`;
}

/**
 * Plain-text "$ 6.900 + IVA" with non-breaking spaces.
 */
export function formatARSPlusIvaText(amount) {
  return `${formatARS(amount)}${NBSP}${PLUS_IVA_TEXT}`;
}

/**
 * HTML "$ 6.900 + IVA" with non-breaking span.
 */
export function formatARSPlusIvaHtml(amount) {
  return `<span class="nowrap">${formatARS(amount)}</span> ${plusIvaHtml()}`;
}
