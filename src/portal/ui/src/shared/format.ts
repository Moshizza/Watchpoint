import { formatDateTime, formatNumber, useCulture } from '@watchpoint/i18n';

/** Days, times, numbers and countries as the person's language writes them. */
export function useFormat() {
  const { culture } = useCulture();
  const latin = culture === 'ar' ? 'ar-u-nu-latn' : culture;
  return {
    /** A day as `2030-01-31`: the same one everywhere on earth. */
    day: (day: string) =>
      new Intl.DateTimeFormat(latin, { dateStyle: 'medium', timeZone: 'UTC' }).format(new Date(day)),
    /** A month by any day of it. */
    month: (day: string) =>
      new Intl.DateTimeFormat(latin, { year: 'numeric', month: 'long', timeZone: 'UTC' }).format(new Date(day)),
    time: (at: string) =>
      formatDateTime(at, { culture, timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone, style: 'short' }),
    number: (number: number) => formatNumber(number, { culture }),
    country: (code: string) => new Intl.DisplayNames([culture], { type: 'region', fallback: 'code' }).of(code) ?? code,
  };
}
