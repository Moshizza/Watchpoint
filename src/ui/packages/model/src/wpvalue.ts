/** The JSON form of a typed value (spec K §10): `{"k":"dec","v":"21.5"}`. */
export type WpValue =
  | { readonly k: 'null' }
  | { readonly k: 'bool'; readonly v: boolean }
  | { readonly k: 'int'; readonly v: number }
  /** Decimals are strings on the wire to keep precision. */
  | { readonly k: 'dec'; readonly v: string }
  | { readonly k: 'enum'; readonly v: string }
  | { readonly k: 'str'; readonly v: string }
  /** ISO 8601 UTC instant. */
  | { readonly k: 'ts'; readonly v: string }
  /** ISO 8601 duration, e.g. `PT10S`. */
  | { readonly k: 'dur'; readonly v: string }
  /** `[lat, lon]` or `[lat, lon, alt]`. */
  | { readonly k: 'geo'; readonly v: readonly number[] }
  | { readonly k: 'list'; readonly v: readonly WpValue[] }
  | { readonly k: 'obj'; readonly v: Readonly<Record<string, unknown>> };

export type WpValueKind = WpValue['k'];

/** The part of a capability property definition that value formatting needs (spec SCM §4). */
export interface PropertyDefinitionLite {
  readonly valueType?: string;
  readonly unit?: string | null;
  readonly decimals?: number | null;
  readonly enumValues?: readonly { readonly code: string }[] | null;
}

export interface FormatOptions {
  /** Translated label of an enum code (e.g. `types.ac.door.doorPosition.open`); the code itself when absent. */
  enumLabel?: (code: string, property: PropertyDefinitionLite | undefined) => string | undefined;
  /** Labels of `true`/`false`. */
  boolLabel?: (value: boolean) => string;
  /** IANA time zone for timestamps (site or user time zone); the runtime default when absent. */
  timeZone?: string;
  /** Digits: Western by default, also for Arabic locales (spec UIC §8). */
  numbering?: 'latn' | 'arab';
}

const kinds: ReadonlySet<string> = new Set([
  'null',
  'bool',
  'int',
  'dec',
  'enum',
  'str',
  'ts',
  'dur',
  'geo',
  'list',
  'obj',
]);

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/** Parses the JSON form of a value (a string or an already parsed object); throws on anything else. */
export function parseWpValue(input: string | unknown): WpValue {
  const parsed: unknown = typeof input === 'string' ? JSON.parse(input) : input;
  if (!isRecord(parsed) || typeof parsed['k'] !== 'string' || !kinds.has(parsed['k'])) {
    throw new Error('not a WpValue');
  }
  const k = parsed['k'] as WpValueKind;
  const v = parsed['v'];
  const bad = () => new Error(`invalid WpValue of kind ${k}`);
  switch (k) {
    case 'null':
      return { k };
    case 'bool':
      if (typeof v !== 'boolean') throw bad();
      return { k, v };
    case 'int':
      if (typeof v !== 'number' || !Number.isFinite(v)) throw bad();
      return { k, v };
    case 'dec':
    case 'enum':
    case 'str':
    case 'ts':
    case 'dur':
      if (typeof v !== 'string') throw bad();
      return { k, v };
    case 'geo':
      if (!Array.isArray(v) || v.length < 2 || v.length > 3 || !v.every((n) => typeof n === 'number')) throw bad();
      return { k, v: v as number[] };
    case 'list':
      if (!Array.isArray(v)) throw bad();
      return { k, v: v.map((item) => parseWpValue(item)) };
    case 'obj':
      if (!isRecord(v)) throw bad();
      return { k, v };
  }
}

const nbsp = ' ';

function numberFormat(locale: string, options: FormatOptions, format: Intl.NumberFormatOptions): Intl.NumberFormat {
  const tag = new Intl.Locale(locale).maximize();
  const withDigits = new Intl.Locale(tag.toString(), { numberingSystem: options.numbering ?? 'latn' });
  return new Intl.NumberFormat(withDigits.toString(), format);
}

/** Display symbols of the UCUM codes MOD converts between (MOD §5.3); any other text is shown as given. */
const ucumSymbols: Readonly<Record<string, string>> = {
  Cel: '°C',
  '[degF]': '°F',
  'W.h': 'Wh',
  'kW.h': 'kWh',
  'MW.h': 'MWh',
  m3: 'm³',
  'm3/h': 'm³/h',
  '1': '',
};

/** Symbol to show for a unit: a UCUM code (`Cel`) becomes its symbol (`°C`); free text (`°C`, `lx`) stays. */
export function unitSymbol(unit: string): string {
  return ucumSymbols[unit] ?? unit;
}

function withUnit(text: string, property: PropertyDefinitionLite | undefined): string {
  const unit = property?.unit;
  if (unit === undefined || unit === null || unit === '') {
    return text;
  }
  // Degrees and percent attach closely in most notations; the others take a no-break space.
  return unit === '%' || unit === '°' ? `${text}${nbsp}${unit}` : `${text}${nbsp}${unit}`;
}

const durationUnits = [
  ['D', 'day'],
  ['H', 'hour'],
  ['M', 'minute'],
  ['S', 'second'],
] as const;

/** Formats an ISO 8601 duration such as `PT1H30M` with localised unit names. */
export function formatDuration(iso: string, locale: string, options: FormatOptions = {}): string {
  const match = /^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+(?:\.\d+)?)S)?)?$/.exec(iso);
  if (match === null) {
    return iso;
  }
  const parts: string[] = [];
  durationUnits.forEach(([, unit], index) => {
    const amount = Number(match[index + 1] ?? '0');
    if (amount > 0) {
      parts.push(numberFormat(locale, options, { style: 'unit', unit, unitDisplay: 'narrow' }).format(amount));
    }
  });
  return parts.length > 0
    ? parts.join(' ')
    : numberFormat(locale, options, { style: 'unit', unit: 'second', unitDisplay: 'narrow' }).format(0);
}

/** Formats a value for display with the property's unit, decimals and enum labels (spec UIC §7). */
export function formatWpValue(
  value: WpValue,
  property: PropertyDefinitionLite | undefined,
  locale: string,
  options: FormatOptions = {},
): string {
  switch (value.k) {
    case 'null':
      return '—';
    case 'bool':
      return options.boolLabel?.(value.v) ?? String(value.v);
    case 'int':
      return withUnit(numberFormat(locale, options, { maximumFractionDigits: 0 }).format(value.v), property);
    case 'dec': {
      const decimals = property?.decimals ?? undefined;
      const format: Intl.NumberFormatOptions =
        decimals === undefined
          ? { maximumFractionDigits: 20 }
          : { minimumFractionDigits: decimals, maximumFractionDigits: decimals };
      return withUnit(numberFormat(locale, options, format).format(Number(value.v)), property);
    }
    case 'enum':
      return options.enumLabel?.(value.v, property) ?? value.v;
    case 'str':
      return value.v;
    case 'ts': {
      const instant = new Date(value.v);
      if (Number.isNaN(instant.getTime())) {
        return value.v;
      }
      return new Intl.DateTimeFormat(locale, {
        dateStyle: 'medium',
        timeStyle: 'medium',
        ...(options.timeZone === undefined ? {} : { timeZone: options.timeZone }),
        numberingSystem: options.numbering ?? 'latn',
      }).format(instant);
    }
    case 'dur':
      return formatDuration(value.v, locale, options);
    case 'geo': {
      const format = numberFormat(locale, options, { minimumFractionDigits: 5, maximumFractionDigits: 5 });
      return value.v.map((n) => format.format(n)).join(', ');
    }
    case 'list':
      return value.v.map((item) => formatWpValue(item, property, locale, options)).join(', ');
    case 'obj':
      return JSON.stringify(value.v);
  }
}
