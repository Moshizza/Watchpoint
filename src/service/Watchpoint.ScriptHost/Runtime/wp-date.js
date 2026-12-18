// @wp/date (SCR §5): a small date utility subset with date-fns names and semantics (UTC unless stated).
const ms = (d) => (d instanceof Date ? d.getTime() : new Date(d).getTime());
export const addMilliseconds = (d, n) => new Date(ms(d) + n);
export const addSeconds = (d, n) => addMilliseconds(d, n * 1000);
export const addMinutes = (d, n) => addMilliseconds(d, n * 60000);
export const addHours = (d, n) => addMilliseconds(d, n * 3600000);
export const addDays = (d, n) => addMilliseconds(d, n * 86400000);
export const differenceInMilliseconds = (a, b) => ms(a) - ms(b);
export const differenceInSeconds = (a, b) => Math.trunc(differenceInMilliseconds(a, b) / 1000);
export const differenceInMinutes = (a, b) => Math.trunc(differenceInMilliseconds(a, b) / 60000);
export const differenceInHours = (a, b) => Math.trunc(differenceInMilliseconds(a, b) / 3600000);
export const isBefore = (a, b) => ms(a) < ms(b);
export const isAfter = (a, b) => ms(a) > ms(b);
export const startOfDay = (d) => { const x = new Date(ms(d)); x.setUTCHours(0, 0, 0, 0); return x; };
export const formatISO = (d) => new Date(ms(d)).toISOString();
export const parseISO = (s) => new Date(s);
