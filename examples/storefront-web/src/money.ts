// Convention: money is always carried as integer minor units plus an ISO-4217 currency code.
const ZERO_DECIMAL = new Set(["JPY", "KRW"]);

export function formatMoney(minor: number, currency: string): string {
  const digits = ZERO_DECIMAL.has(currency) ? 0 : 2;
  return new Intl.NumberFormat(undefined, { style: "currency", currency }).format(minor / 10 ** digits);
}
