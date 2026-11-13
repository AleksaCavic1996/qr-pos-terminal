// Amounts are decimal strings end to end ("450.00"). Nothing here turns money into a
// floating point number; the API stores whole minor units.

/** Turns what the cashier typed ("450", "450,5", "1.250,00") into "450.00", or null if it is not an amount. */
export function normalizeAmount(input: string): string | null {
  const text = input.trim().replace(/\s/g, '');
  // Serbian notation: dot for thousands, comma for decimals. A lone dot is also taken as the decimal mark.
  const candidate = text.includes(',') ? text.replace(/\./g, '').replace(',', '.') : text;
  const match = /^(\d{1,9})(?:\.(\d{1,2}))?$/.exec(candidate);
  if (!match) return null;
  const whole = match[1].replace(/^0+(?=\d)/, '');
  const fraction = (match[2] ?? '').padEnd(2, '0');
  if (/^0+$/.test(whole + fraction)) return null;
  return `${whole}.${fraction}`;
}

/** "1250.50" -> "1.250,50" for display. */
export function formatAmount(amount: string): string {
  const [whole, fraction = '00'] = amount.split('.');
  return `${whole.replace(/\B(?=(\d{3})+(?!\d))/g, '.')},${fraction}`;
}
