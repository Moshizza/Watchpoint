import i18next, { type i18n, type TFunction } from 'i18next';
import ICU from 'i18next-icu';
import { IntlMessageFormat } from 'intl-messageformat';
import { useCallback, useSyncExternalStore } from 'react';
import { initReactI18next } from 'react-i18next';

import appAr from '../locales/ar/app.json' with { type: 'json' };
import commonAr from '../locales/ar/common.json' with { type: 'json' };
import errorsAr from '../locales/ar/errors.json' with { type: 'json' };
import appEn from '../locales/en/app.json' with { type: 'json' };
import commonEn from '../locales/en/common.json' with { type: 'json' };
import errorsEn from '../locales/en/errors.json' with { type: 'json' };
import appFr from '../locales/fr/app.json' with { type: 'json' };
import commonFr from '../locales/fr/common.json' with { type: 'json' };
import errorsFr from '../locales/fr/errors.json' with { type: 'json' };
import { pseudoArXB, pseudoEnXA } from './pseudo.ts';
import type { ApiError, NetworkError } from './types.ts';

export const packageName = '@watchpoint/i18n';

export * from './pseudo.ts';
export * from './types.ts';

export const SUPPORTED_CULTURES = ['en', 'fr', 'ar', 'en-XA', 'ar-XB'] as const;
export type SupportedCulture = (typeof SUPPORTED_CULTURES)[number];

const FSI = '\u2068';
const PDI = '\u2069';

export function bidiIsolate(text: string): string {
  return `${FSI}${text}${PDI}`;
}

export function isRtl(culture: string): boolean {
  const norm = culture.toLowerCase().split('-')[0];
  return norm === 'ar' || culture === 'ar-XB';
}

function transformBundle(bundle: Record<string, unknown>, transformer: (s: string) => string): Record<string, unknown> {
  const result: Record<string, unknown> = {};
  for (const [key, value] of Object.entries(bundle)) {
    if (typeof value === 'string') {
      result[key] = transformer(value);
    } else if (value && typeof value === 'object' && !Array.isArray(value)) {
      result[key] = transformBundle(value as Record<string, unknown>, transformer);
    } else {
      result[key] = value;
    }
  }
  return result;
}

const resources = {
  en: { app: appEn, common: commonEn, errors: errorsEn },
  fr: { app: appFr, common: commonFr, errors: errorsFr },
  ar: { app: appAr, common: commonAr, errors: errorsAr },
  'en-XA': {
    app: transformBundle(appEn as Record<string, unknown>, pseudoEnXA),
    common: transformBundle(commonEn as Record<string, unknown>, pseudoEnXA),
    errors: transformBundle(errorsEn as Record<string, unknown>, pseudoEnXA),
  },
  'ar-XB': {
    app: transformBundle(appAr as Record<string, unknown>, pseudoArXB),
    common: transformBundle(commonAr as Record<string, unknown>, pseudoArXB),
    errors: transformBundle(errorsAr as Record<string, unknown>, pseudoArXB),
  },
};

export interface InitI18nOptions {
  culture?: string;
  fetchTypesBundle?: (culture: string) => Promise<object>;
}

export interface CachedBundle {
  etag: string | undefined;
  data: object;
}

const typesBundleCache = new Map<string, CachedBundle>();

export async function fetchWithEtagCache(
  culture: string,
  fetcher?: (culture: string) => Promise<{ etag?: string; data: object } | object>,
): Promise<object> {
  const cached = typesBundleCache.get(culture);
  if (!fetcher) {
    return cached?.data ?? {};
  }
  const result = await fetcher(culture);
  if ('data' in result && typeof result === 'object' && result !== null) {
    const withEtag = result as { etag?: string; data: object };
    typesBundleCache.set(culture, { etag: withEtag.etag, data: withEtag.data });
    return withEtag.data;
  }
  typesBundleCache.set(culture, { etag: cached?.etag, data: result });
  return result;
}

let i18nInstance: i18n | null = null;
let typesFetcher: ((culture: string) => Promise<object>) | undefined;
const listeners = new Set<() => void>();

/** Counts the `types` bundles that arrived after the first drawing, so that texts already on screen are drawn again. */
let typesVersion = 0;
const typesRetries = new Map<string, ReturnType<typeof setTimeout>>();
/**
 * A request for the `types` bundle is given up after this long (by the app, which sends it): the app starts without these texts,
 * and they come with a later try.
 */
export const textsLimitMs = 10_000;
const FIRST_RETRY_MS = 2_000;
const LONGEST_RETRY_MS = 60_000;
/** A node may get a package after the bundle was read; a missing package text asks again, not more often than this. */
const MISSING_TEXT_MS = 30_000;
let typesAskedAt = 0;
let missingTextTimer: ReturnType<typeof setTimeout> | undefined;

function askForMissingText(): void {
  if (missingTextTimer !== undefined || typesFetcher === undefined) {
    return;
  }
  missingTextTimer = setTimeout(
    () => {
      missingTextTimer = undefined;
      void reloadTypesBundle();
    },
    Math.max(0, typesAskedAt + MISSING_TEXT_MS - Date.now()),
  );
}

/**
 * Adds the server's `types` bundle for `culture` (device types, capabilities, package texts). A failed fetch keeps the
 * fallback and is tried again, at growing intervals, until the bundle arrives.
 */
async function loadTypesBundle(instance: i18n, culture: string): Promise<void> {
  if (!typesFetcher || typesRetries.has(culture) || instance.hasResourceBundle(culture, 'types')) {
    return;
  }
  try {
    const types = await typesFetcher(culture);
    instance.addResourceBundle(culture, 'types', types, true, true);
  } catch {
    // Types texts fall back to `en` or the raw id in the meantime.
    retryTypesBundle(instance, culture, FIRST_RETRY_MS);
  }
}

function retryTypesBundle(instance: i18n, culture: string, delay: number): void {
  const fetcher = typesFetcher;
  typesRetries.set(
    culture,
    setTimeout(() => {
      // An answer that comes after `initI18n` ran again belongs to the earlier instance: it is dropped.
      void fetcher?.(culture).then(
        (types) => {
          if (fetcher === typesFetcher) {
            typesRetries.delete(culture);
            instance.addResourceBundle(culture, 'types', types, true, true);
            typesArrived();
          }
        },
        () => {
          if (fetcher === typesFetcher) {
            retryTypesBundle(instance, culture, Math.min(delay * 2, LONGEST_RETRY_MS));
          }
        },
      );
    }, delay),
  );
}

function typesArrived(): void {
  typesVersion++;
  notify();
}

/**
 * Fetches the server's `types` bundle again for the current culture (and `en`), after a package was installed or when a
 * package text is missing: the texts then show without a restart. A failed fetch keeps the texts there are.
 */
export async function reloadTypesBundle(): Promise<void> {
  const instance = i18nInstance;
  if (instance === null || typesFetcher === undefined) {
    return;
  }
  const fetcher = typesFetcher;
  typesAskedAt = Date.now();
  let changed = false;
  await Promise.all(
    [...new Set([instance.language, 'en'])].map(async (culture) => {
      try {
        const types = await fetcher(culture);
        const before = JSON.stringify(instance.getResourceBundle(culture, 'types'));
        instance.addResourceBundle(culture, 'types', types, true, true);
        changed ||= before !== JSON.stringify(instance.getResourceBundle(culture, 'types'));
      } catch {
        // Keep the bundle there is.
      }
    }),
  );
  // Nothing new, nothing drawn again: a text nobody has would otherwise be asked for without end.
  if (changed) {
    typesArrived();
  }
}

function notify() {
  for (const cb of listeners) {
    cb();
  }
}

export async function initI18n(options?: InitI18nOptions): Promise<i18n> {
  const culture = options?.culture ?? 'en';
  const instance = i18next.createInstance();
  const icu = new ICU();

  await instance
    .use(icu)
    .use(initReactI18next)
    .init({
      lng: culture,
      fallbackLng: 'en',
      supportedLngs: SUPPORTED_CULTURES,
      defaultNS: 'app',
      ns: ['app', 'common', 'errors', 'types'],
      // A copy per instance: i18next adds bundles (the server `types`) into the object it is given.
      resources: Object.fromEntries(Object.entries(resources).map(([c, b]) => [c, { ...b }])),
      interpolation: {
        escapeValue: false,
      },
      parseMissingKeyHandler(key) {
        const isProd =
          typeof globalThis !== 'undefined' &&
          'process' in globalThis &&
          (globalThis as { process?: { env?: Record<string, string> } }).process?.env?.['NODE_ENV'] === 'production';
        if (!isProd) {
          return `⟦${key}⟧`;
        }
        return key;
      },
      saveMissing: true,
      missingKeyHandler(_cultures, namespace, key) {
        if (namespace === 'types' && key.startsWith('packages.')) {
          askForMissingText();
        }
      },
    });

  typesRetries.forEach((timer) => clearTimeout(timer));
  typesRetries.clear();
  clearTimeout(missingTextTimer);
  missingTextTimer = undefined;
  typesAskedAt = Date.now();
  typesFetcher = options?.fetchTypesBundle;
  await loadTypesBundle(instance, culture);
  if (culture !== 'en') {
    // fallbackLng is `en`: without its bundle, a text missing from the culture's bundle shows the raw id.
    await loadTypesBundle(instance, 'en');
  }

  if (typeof document !== 'undefined' && document.documentElement) {
    document.documentElement.lang = culture;
    document.documentElement.dir = isRtl(culture) ? 'rtl' : 'ltr';
  }

  i18nInstance = instance;
  instance.on('languageChanged', (lng) => {
    if (typeof document !== 'undefined' && document.documentElement) {
      document.documentElement.lang = lng;
      document.documentElement.dir = isRtl(lng) ? 'rtl' : 'ltr';
    }
    notify();
  });

  return instance;
}

export function getI18n(): i18n {
  if (!i18nInstance) {
    const instance = i18next.createInstance();
    const icu = new ICU();
    void instance.use(icu).init({
      lng: 'en',
      fallbackLng: 'en',
      supportedLngs: SUPPORTED_CULTURES,
      defaultNS: 'app',
      ns: ['app', 'common', 'errors', 'types'],
      resources,
      interpolation: { escapeValue: false },
    });
    i18nInstance = instance;
  }
  return i18nInstance;
}

/** The ICU text of a key in the reader's language, else in the one it falls back to. */
function rawText(inst: i18n, ns: string, key: string): string | undefined {
  const at = key.indexOf(':');
  const [space, path] = at < 0 ? [ns, key] : [key.slice(0, at), key.slice(at + 1)];
  for (const language of inst.languages ?? [inst.language]) {
    const text: unknown = inst.getResource(language, space, path);
    if (typeof text === 'string') {
      return text;
    }
  }
  return undefined;
}

/** The arguments a text chooses by (`{reason, select, …}`): they must arrive as they are. */
function selectors(inst: i18n, ns: string, key: string): Set<string> {
  const text = rawText(inst, ns, key) ?? '';
  return new Set([...text.matchAll(/\{\s*(\w+)\s*,\s*select\s*,/g)].map((match) => match[1] ?? ''));
}

type IcuNodes = ReturnType<IntlMessageFormat['getAst']>;

function namesIn(nodes: IcuNodes, names: Set<string>): void {
  for (const node of nodes) {
    // A text and the `#` of a plural name nothing; a tag has a name, but not that of an argument.
    if ('value' in node && !('children' in node) && node.type !== icuLiteral) {
      names.add(node.value);
    }
    if ('children' in node) {
      namesIn(node.children, names);
    }
    if ('options' in node) {
      Object.values(node.options).forEach((option) => namesIn(option.value, names));
    }
  }
}

/** `TYPE.literal` of the ICU parser. */
const icuLiteral = 0;

/** The arguments that the text of `key` names, in every branch of it: without a value for one, the text cannot be shown. */
export function textArguments(key: string, ns = 'app'): readonly string[] {
  const inst = getI18n();
  const text = rawText(inst, ns, key);
  if (text === undefined) {
    return [];
  }
  const names = new Set<string>();
  try {
    namesIn(new IntlMessageFormat(text, 'en').getAst(), names);
  } catch {
    // A text that is no ICU is shown as it is.
  }
  return [...names];
}

/** A time as the API writes it (K §5.4): the whole text is ISO 8601 with its offset, so no name or serial number counts as one. */
const isoInstant = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$/;

let readerTimeZone: string | undefined;
let ownTimeZone: string | undefined;

const browserTimeZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone;

/**
 * The time zone in which the texts show the times among their arguments, and the reader's own; the browser's until they are
 * set. A time in another zone than the reader's own says so.
 */
export function setReaderTimeZone(timeZone: string | undefined, own?: string): void {
  if (timeZone !== readerTimeZone || own !== ownTimeZone) {
    readerTimeZone = timeZone;
    ownTimeZone = own;
    notify();
  }
}

/** The short name of a time zone at a moment, such as "EDT" or "GMT+4". */
function zoneName(culture: string, timeZone: string, at: string): string {
  const parts = new Intl.DateTimeFormat(culture, { timeZone, timeZoneName: 'short' }).formatToParts(new Date(at));
  return parts.find((part) => part.type === 'timeZoneName')?.value ?? timeZone;
}

/** An argument as the reader sees it: a time in their language and time zone, any other text as it is. */
function shownArgument(inst: i18n, text: string): string {
  if (!isoInstant.test(text) || Number.isNaN(Date.parse(text))) {
    return bidiIsolate(text);
  }
  const timeZone = readerTimeZone ?? browserTimeZone();
  const time = formatDateTime(text, { culture: inst.language, timeZone, style: 'short' });
  const foreign = timeZone !== (ownTimeZone ?? browserTimeZone());
  return bidiIsolate(foreign ? `${time} (${zoneName(inst.language, timeZone, text)})` : time);
}

/** Writes the arguments for the reader and isolates their direction, except those that only choose the wording. */
function isolateArguments(
  inst: i18n,
  ns: string,
  key: string,
  args: Readonly<Record<string, unknown>>,
): Record<string, unknown> {
  const chosenBy = Object.values(args).some((v) => typeof v === 'string') ? selectors(inst, ns, key) : new Set();
  return Object.fromEntries(
    Object.entries(args).map(([k, v]) => [k, typeof v === 'string' && !chosenBy.has(k) ? shownArgument(inst, v) : v]),
  );
}

export function useT(ns = 'app'): (key: string, args?: Record<string, unknown>) => string {
  const inst = getI18n();
  const texts = useSyncExternalStore(
    (onStoreChange) => {
      listeners.add(onStoreChange);
      return () => {
        listeners.delete(onStoreChange);
      };
    },
    () => `${inst.language} ${typesVersion} ${readerTimeZone ?? ''} ${ownTimeZone ?? ''}`,
  );

  // A new function when the texts change, so that what was computed from them is computed again.
  return useCallback(
    (key: string, args?: Record<string, unknown>): string => {
      void texts;
      return inst.t(key, { ns, ...(args === undefined ? {} : isolateArguments(inst, ns, key, args)) });
    },
    [inst, ns, texts],
  );
}

/** Switches the UI culture: loads its `types` bundle first (once), then the language, `lang` and `dir`. */
export async function changeCulture(culture: string): Promise<void> {
  const inst = getI18n();
  await loadTypesBundle(inst, culture);
  await inst.changeLanguage(culture);
  if (typeof document !== 'undefined' && document.documentElement) {
    document.documentElement.lang = culture;
    document.documentElement.dir = isRtl(culture) ? 'rtl' : 'ltr';
  }
  notify();
}

export function useCulture(): { culture: string; dir: 'ltr' | 'rtl'; setCulture(c: string): Promise<void> } {
  const inst = getI18n();
  const culture = useSyncExternalStore(
    (onStoreChange) => {
      listeners.add(onStoreChange);
      return () => {
        listeners.delete(onStoreChange);
      };
    },
    () => inst.language || 'en',
  );

  const setCulture = useCallback((c: string) => changeCulture(c), []);

  return {
    culture,
    dir: isRtl(culture) ? 'rtl' : 'ltr',
    setCulture,
  };
}

export function translateError(
  e: ApiError | NetworkError,
  t: TFunction,
): { title: string; fields: Record<string, string> } {
  const code = e.code;
  const args = ('args' in e && e.args ? e.args : {}) as Record<string, unknown>;

  const isolatedArgs: Record<string, unknown> = { ns: 'errors' };
  for (const [k, v] of Object.entries(args)) {
    isolatedArgs[k] = typeof v === 'string' ? shownArgument(getI18n(), v) : v;
  }

  const titleKey = `errors:${code}`;
  const translatedTitle = t(titleKey, isolatedArgs);
  const title =
    translatedTitle !== titleKey && !translatedTitle.startsWith('⟦')
      ? translatedTitle
      : 'message' in e && e.message
        ? e.message
        : code;

  const fields: Record<string, string> = {};
  if ('fieldErrors' in e && e.fieldErrors) {
    for (const [field, fieldCode] of Object.entries(e.fieldErrors)) {
      const fieldKey = `errors:${fieldCode}`;
      const translatedField = t(fieldKey, { ns: 'errors', field });
      fields[field] = translatedField !== fieldKey && !translatedField.startsWith('⟦') ? translatedField : fieldCode;
    }
  }

  return { title, fields };
}

export function formatDateTime(
  d: Date | string,
  opts: { culture: string; timeZone: string; style?: 'short' | 'medium' | 'long' },
): string {
  const date = typeof d === 'string' ? new Date(d) : d;
  const style = opts.style ?? 'medium';

  let dateStyle: 'short' | 'medium' | 'long' = 'medium';
  let timeStyle: 'short' | 'medium' | 'long' = 'medium';

  if (style === 'short') {
    dateStyle = 'short';
    timeStyle = 'short';
  } else if (style === 'long') {
    dateStyle = 'long';
    timeStyle = 'long';
  }

  const baseCulture = opts.culture === 'ar' ? 'ar-u-nu-latn' : opts.culture;

  return new Intl.DateTimeFormat(baseCulture, {
    dateStyle,
    timeStyle,
    timeZone: opts.timeZone,
  }).format(date);
}

export function formatNumber(
  n: number,
  opts: { culture: string; unit?: string; decimals?: number; numberingSystem?: string },
): string {
  const culture = opts.culture;
  const numberingSystem = opts.numberingSystem ?? (culture.startsWith('ar') ? 'latn' : undefined);

  const formatterOpts: Intl.NumberFormatOptions = {};

  if (opts.decimals !== undefined) {
    formatterOpts.minimumFractionDigits = opts.decimals;
    formatterOpts.maximumFractionDigits = opts.decimals;
  }

  if (numberingSystem) {
    formatterOpts.numberingSystem = numberingSystem;
  }

  if (opts.unit) {
    const numStr = new Intl.NumberFormat(culture, formatterOpts).format(n);
    return `${numStr} ${opts.unit}`;
  }

  return new Intl.NumberFormat(culture, formatterOpts).format(n);
}

export function formatDuration(iso: string, culture: string): string {
  const regex = /P(?:([0-9]+)D)?(?:T(?:([0-9]+)H)?(?:([0-9]+)M)?(?:([0-9]+(?:\.[0-9]+)?)S)?)?/;
  const matches = regex.exec(iso);
  if (!matches) return iso;

  const days = parseInt(matches[1] ?? '0', 10);
  const hours = parseInt(matches[2] ?? '0', 10);
  const minutes = parseInt(matches[3] ?? '0', 10);
  const seconds = Number(matches[4] ?? '0');

  const parts: string[] = [];

  if (culture.startsWith('fr')) {
    if (days > 0) parts.push(`${days} j`);
    if (hours > 0) parts.push(`${hours} h`);
    if (minutes > 0) parts.push(`${minutes} min`);
    if (seconds > 0 || parts.length === 0) parts.push(`${seconds} s`);
  } else if (culture.startsWith('ar')) {
    if (days > 0) parts.push(`${days} ي`);
    if (hours > 0) parts.push(`${hours} س`);
    if (minutes > 0) parts.push(`${minutes} د`);
    if (seconds > 0 || parts.length === 0) parts.push(`${seconds} ث`);
  } else {
    if (days > 0) parts.push(`${days} d`);
    if (hours > 0) parts.push(`${hours} h`);
    if (minutes > 0) parts.push(`${minutes} min`);
    if (seconds > 0 || parts.length === 0) parts.push(`${seconds} s`);
  }

  return parts.join(' ');
}
