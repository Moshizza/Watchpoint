import { isWhiteSpace } from './lexer.ts';

/**
 * Instants and durations with the .NET semantics of the C# implementation: instants are epoch
 * milliseconds (a `WpValue` timestamp keeps milliseconds), durations are `TimeSpan` ticks (100 ns).
 */

export const TICKS_PER_MS = 10_000n;
const TICKS_PER_SECOND = 10_000_000n;
const TICKS_PER_MINUTE = 60n * TICKS_PER_SECOND;
const TICKS_PER_HOUR = 60n * TICKS_PER_MINUTE;
const TICKS_PER_DAY = 24n * TICKS_PER_HOUR;
/** `DateTime.UnixEpoch.Ticks`. */
const EPOCH_TICKS = 621_355_968_000_000_000n;
/** `DateTimeOffset.MaxValue.UtcTicks`. */
const MAX_TICKS = 3_155_378_975_999_999_999n;
const TIMESPAN_MAX = (1n << 63n) - 1n;
const TIMESPAN_MIN = -(1n << 63n);

/** Days since 1970-01-01 of a proleptic Gregorian date (H. Hinnant's algorithm). */
function daysFromCivil(year: number, month: number, day: number): number {
  const y = month <= 2 ? year - 1 : year;
  const era = Math.floor(y / 400);
  const yoe = y - era * 400;
  const doy = Math.floor((153 * (month + (month > 2 ? -3 : 9)) + 2) / 5) + day - 1;
  const doe = yoe * 365 + Math.floor(yoe / 4) - Math.floor(yoe / 100) + doy;
  return era * 146097 + doe - 719468;
}

function civilFromDays(days: number): { year: number; month: number; day: number } {
  const z = days + 719468;
  const era = Math.floor(z / 146097);
  const doe = z - era * 146097;
  const yoe = Math.floor((doe - Math.floor(doe / 1460) + Math.floor(doe / 36524) - Math.floor(doe / 146096)) / 365);
  const doy = doe - (365 * yoe + Math.floor(yoe / 4) - Math.floor(yoe / 100));
  const mp = Math.floor((5 * doy + 2) / 153);
  const day = doy - Math.floor((153 * mp + 2) / 5) + 1;
  const month = mp < 10 ? mp + 3 : mp - 9;
  return { year: yoe + era * 400 + (month <= 2 ? 1 : 0), month, day };
}

function daysInMonth(year: number, month: number): number {
  const leap = (year % 4 === 0 && year % 100 !== 0) || year % 400 === 0;
  return [31, leap ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31][month - 1] ?? 0;
}

const ISO = /^(\d{4})-(\d{2})-(\d{2})(?:T(\d{2}):(\d{2})(?::(\d{2})(?:\.(\d{1,7}))?)?(Z|([+-])(\d{2}):(\d{2}))?)?$/;

/** Ticks (since 0001-01-01) of an instant given as epoch milliseconds. */
export function msToTicks(ms: number): bigint {
  return BigInt(ms) * TICKS_PER_MS + EPOCH_TICKS;
}

/**
 * Instant (epoch ms) from ticks, truncated to the millisecond like `WpValue.Timestamp`;
 * undefined outside the `DateTimeOffset` range.
 */
export function ticksToMs(ticks: bigint): number | undefined {
  if (ticks < 0n || ticks > MAX_TICKS) {
    return undefined;
  }
  return Number((ticks - (ticks % TICKS_PER_MS) - EPOCH_TICKS) / TICKS_PER_MS);
}

/** `timestamp("...")`: ISO 8601 only, UTC when no offset is given (C# `IsoTimestamp`). */
export function parseIsoTimestamp(text: string): number | undefined {
  const m = ISO.exec(text);
  if (m === null) {
    return undefined;
  }
  const num = (i: number): number => Number(m[i] ?? '0');
  const [year, month, day, hour, minute, second] = [num(1), num(2), num(3), num(4), num(5), num(6)];
  if (year < 1 || month < 1 || month > 12 || day < 1 || day > daysInMonth(year, month)) {
    return undefined;
  }
  if (hour > 23 || minute > 59 || second > 59) {
    return undefined;
  }
  let offsetMinutes = 0;
  if (m[9] !== undefined) {
    const oh = num(10);
    const om = num(11);
    if (om > 59 || oh * 60 + om > 14 * 60) {
      return undefined;
    }
    offsetMinutes = (oh * 60 + om) * (m[9] === '-' ? -1 : 1);
  }
  const fraction = BigInt((m[7] ?? '').padEnd(7, '0'));
  const localTicks =
    BigInt(daysFromCivil(year, month, day)) * TICKS_PER_DAY +
    EPOCH_TICKS +
    BigInt(hour) * TICKS_PER_HOUR +
    BigInt(minute) * TICKS_PER_MINUTE +
    BigInt(second) * TICKS_PER_SECOND +
    fraction;
  if (localTicks > MAX_TICKS) {
    return undefined;
  }
  return ticksToMs(localTicks - BigInt(offsetMinutes) * TICKS_PER_MINUTE);
}

const pad = (value: number, width: number): string => String(value).padStart(width, '0');

/** `yyyy-MM-ddTHH:mm:ss.fffZ`, as the C# `UtcDateTimeOffsetConverter`. */
export function formatTimestamp(ms: number): string {
  const days = Math.floor(ms / 86_400_000);
  const rest = ms - days * 86_400_000;
  const { year, month, day } = civilFromDays(days);
  const hours = Math.floor(rest / 3_600_000);
  const minutes = Math.floor((rest % 3_600_000) / 60_000);
  const seconds = Math.floor((rest % 60_000) / 1000);
  return `${pad(year, 4)}-${pad(month, 2)}-${pad(day, 2)}T${pad(hours, 2)}:${pad(minutes, 2)}:${pad(seconds, 2)}.${pad(rest % 1000, 3)}Z`;
}

const XML_DURATION =
  /^(-)?P(?:(\d+)Y)?(?:(\d+)M)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(?:(\d+)(?:\.(\d*))?|\.(\d*))S)?)?$/;
const INT_MAX = 2_147_483_647n;

/**
 * `duration("...")`: `XmlConvert.ToTimeSpan` (xs:duration): Y = 365 days, M = 30 days, no weeks,
 * components up to 2^31 − 1, fractions beyond 100 ns truncated, white space around ignored (`string.Trim`).
 */
export function parseXmlDuration(text: string): bigint | undefined {
  let begin = 0;
  let end = text.length;
  while (begin < end && isWhiteSpace(text[begin] ?? '')) {
    begin++;
  }
  while (end > begin && isWhiteSpace(text[end - 1] ?? '')) {
    end--;
  }
  const trimmed = text.slice(begin, end);
  const m = XML_DURATION.exec(trimmed);
  if (m === null || trimmed.endsWith('P') || trimmed.endsWith('T')) {
    return undefined;
  }
  const parts = [m[2], m[3], m[4], m[5], m[6]];
  const wholeSeconds = m[7] ?? (m[9] !== undefined ? '0' : undefined);
  if (parts.every((p) => p === undefined) && wholeSeconds === undefined) {
    return undefined;
  }
  const values: bigint[] = [];
  for (const part of [...parts, wholeSeconds]) {
    const value = BigInt(part ?? '0');
    if (value > INT_MAX) {
      return undefined;
    }
    values.push(value);
  }
  const [years = 0n, months = 0n, days = 0n, hours = 0n, minutes = 0n, seconds = 0n] = values;
  const fractionDigits = (m[8] ?? m[9] ?? '').slice(0, 7).padEnd(7, '0');
  const totalDays = years * 365n + months * 30n + days;
  const ticks =
    totalDays * TICKS_PER_DAY +
    hours * TICKS_PER_HOUR +
    minutes * TICKS_PER_MINUTE +
    seconds * TICKS_PER_SECOND +
    BigInt(fractionDigits);
  if (ticks > TIMESPAN_MAX) {
    return undefined;
  }
  return m[1] === undefined ? ticks : -ticks;
}

/** ISO 8601 text of a duration, as the C# `Iso8601DurationConverter.Format` (`PT0S`, `P1DT2H`, `-PT0.5S`). */
export function formatDuration(ticks: bigint): string {
  if (ticks === 0n) {
    return 'PT0S';
  }
  let out = ticks < 0n ? '-P' : 'P';
  const magnitude = ticks < 0n ? -ticks : ticks;
  const days = magnitude / TICKS_PER_DAY;
  let rest = magnitude % TICKS_PER_DAY;
  const hours = rest / TICKS_PER_HOUR;
  rest %= TICKS_PER_HOUR;
  const minutes = rest / TICKS_PER_MINUTE;
  rest %= TICKS_PER_MINUTE;
  const seconds = rest / TICKS_PER_SECOND;
  const fraction = rest % TICKS_PER_SECOND;
  if (days > 0n) {
    out += `${days}D`;
  }
  if (hours + minutes + seconds + fraction > 0n) {
    out += 'T';
    if (hours > 0n) {
      out += `${hours}H`;
    }
    if (minutes > 0n) {
      out += `${minutes}M`;
    }
    if (seconds + fraction > 0n) {
      out += `${seconds}`;
      if (fraction > 0n) {
        out += `.${fraction.toString().padStart(7, '0').replace(/0+$/, '')}`;
      }
      out += 'S';
    }
  }
  return out;
}

/** Parses an ISO 8601 duration in the form {@link formatDuration} writes (the wire form of a `WpValue`). */
export function parseWireDuration(text: string): bigint | undefined {
  const m = /^(-)?P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)(?:\.(\d{1,7}))?S)?)?$/.exec(text);
  if (m === null || text.endsWith('P') || text.endsWith('T')) {
    return undefined;
  }
  const n = (i: number): bigint => BigInt(m[i] ?? '0');
  const ticks =
    (n(2) * 7n + n(3)) * TICKS_PER_DAY +
    n(4) * TICKS_PER_HOUR +
    n(5) * TICKS_PER_MINUTE +
    n(6) * TICKS_PER_SECOND +
    BigInt((m[7] ?? '').padEnd(7, '0'));
  const signed = m[1] === undefined ? ticks : -ticks;
  return signed < TIMESPAN_MIN || signed > TIMESPAN_MAX ? undefined : signed;
}

/** `TimeSpan` addition with its overflow check. */
export function addTicks(a: bigint, b: bigint): bigint | undefined {
  const sum = a + b;
  return sum < TIMESPAN_MIN || sum > TIMESPAN_MAX ? undefined : sum;
}

const formats = new Map<string, Intl.DateTimeFormat>();

function formatFor(timeZone: string): Intl.DateTimeFormat | undefined {
  let format = formats.get(timeZone);
  if (format === undefined) {
    try {
      format = new Intl.DateTimeFormat('en-US', {
        timeZone,
        hourCycle: 'h23',
        weekday: 'short',
        hour: '2-digit',
        minute: '2-digit',
      });
    } catch {
      return undefined;
    }
    formats.set(timeZone, format);
  }
  return format;
}

/**
 * Whether an IANA zone id is known. Like NodaTime's TZDB provider the id is case-sensitive: an id
 * that only differs from its canonical form by case is not accepted.
 */
export function isKnownTimeZone(timeZone: string): boolean {
  if (timeZone === '' || formatFor(timeZone) === undefined) {
    return false;
  }
  const canonical = formatFor(timeZone)?.resolvedOptions().timeZone ?? '';
  return canonical.toLowerCase() !== timeZone.toLowerCase() || canonical === timeZone;
}

const WEEKDAYS: Readonly<Record<string, number>> = { Mon: 1, Tue: 2, Wed: 3, Thu: 4, Fri: 5, Sat: 6, Sun: 7 };

/** Local hour, minute and ISO day of week (Monday = 1 … Sunday = 7) of an instant in a zone. */
export function localParts(ms: number, timeZone: string): { hour: number; minute: number; dayOfWeek: number } {
  const format = formatFor(timeZone) ?? formatFor('UTC');
  const parts = format?.formatToParts(ms) ?? [];
  const part = (type: string): string => parts.find((p) => p.type === type)?.value ?? '';
  return { hour: Number(part('hour')), minute: Number(part('minute')), dayOfWeek: WEEKDAYS[part('weekday')] ?? 0 };
}
