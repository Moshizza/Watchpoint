import { isRecord, str, type Fields } from './document.ts';

/** The widgets drawn over the plan as real text, so that they are read and follow the live data (spec SYN §4). */
export type Widget =
  | { readonly kind: 'clock' }
  | { readonly kind: 'counters'; readonly location: string }
  /** Both empty: everything the caller sees; both given: of those devices, in those places. */
  | { readonly kind: 'alarms'; readonly devices: readonly string[]; readonly locations: readonly string[] }
  | { readonly kind: 'events'; readonly devices: readonly string[]; readonly locations: readonly string[] }
  | { readonly kind: 'video' }
  | { readonly kind: 'web'; readonly url: string };

const ids = (value: unknown) => (Array.isArray(value) ? value.filter((v): v is string => typeof v === 'string') : []);

function filterOf(e: Fields) {
  const filter = isRecord(e.filter) ? (e.filter as Readonly<Record<string, unknown>>) : {};
  return { devices: ids(filter['devices']), locations: ids(filter['locations']) };
}

export function widgetOf(e: Fields): Widget | undefined {
  if (e.type !== 'widget') {
    return undefined;
  }
  switch (e.widget) {
    case 'clock':
      return { kind: 'clock' };
    case 'webPage': {
      const url = str(e.url);
      return url === undefined ? undefined : { kind: 'web', url };
    }
    case 'videoTile':
      return { kind: 'video' };
    case 'stateCounters': {
      const location = str(e.location);
      return location === undefined ? undefined : { kind: 'counters', location };
    }
    case 'alarmList':
      return { kind: 'alarms', ...filterOf(e) };
    case 'eventList':
      return { kind: 'events', ...filterOf(e) };
    default:
      return undefined;
  }
}

/**
 * Whether a web page may be shown (spec SYN §4): https, at or below an address the server lists, and never of our own
 * origin. The server checked it when the plan was published; the list may have changed since.
 */
export function mayShow(url: string, allowed: readonly string[], own: string): boolean {
  const read = (value: string) => {
    try {
      return new URL(value);
    } catch {
      return undefined;
    }
  };
  const page = url.includes('\\') ? undefined : read(url);
  if (page === undefined || page.protocol !== 'https:' || page.username !== '' || page.origin === own) {
    return false;
  }
  return allowed.some((entry) => {
    const root = read(entry);
    const path = root?.pathname.replace(/\/+$/, '') ?? '';
    return (
      root?.origin === page.origin && (path === '' || page.pathname === path || page.pathname.startsWith(`${path}/`))
    );
  });
}
