import { isRecord, str, type Fields } from './document.ts';

/** The widgets drawn over the plan as real text, so that they are read and follow the live data (spec SYN §4). */
export type Widget =
  | { readonly kind: 'clock' }
  | { readonly kind: 'counters'; readonly location: string }
  /** `devices` empty: every alarm the caller sees. */
  | { readonly kind: 'alarms'; readonly devices: readonly string[] }
  | { readonly kind: 'video' }
  | { readonly kind: 'web'; readonly url: string };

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
    case 'alarmList': {
      const filter = isRecord(e.filter) ? (e.filter as Readonly<Record<string, unknown>>) : {};
      // A filter by place cannot be applied here yet: better no list than one that shows what it should not.
      if (Array.isArray(filter['locations']) && filter['locations'].length > 0) {
        return undefined;
      }
      const devices = Array.isArray(filter['devices']) ? filter['devices'] : [];
      return { kind: 'alarms', devices: devices.filter((d): d is string => typeof d === 'string') };
    }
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
