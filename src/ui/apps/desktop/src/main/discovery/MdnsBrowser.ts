import type { DiscoveredSite } from '../../shared/shell.ts';

/** A service as `bonjour-service` reports it. */
export interface FoundService {
  name: string;
  host?: string;
  port: number;
  addresses?: string[];
  txt?: Record<string, unknown>;
}

/** `bonjour-service`'s `Bonjour`, as far as browsing needs it (faked in tests). */
export interface BonjourLike {
  find(options: { type: string; protocol: 'tcp' }, onUp: (service: FoundService) => void): { stop(): void };
  destroy(): void;
}

export interface BrowseOptions {
  /** How long to listen (spec DSK §10: 3 s). */
  durationMs?: number;
  timers?: { setTimeout(callback: () => void, ms: number): unknown };
  log?: (message: string) => void;
}

/** DNS-SD service type the nodes advertise (`_watchpoint._tcp`, spec DSK §10). */
export const watchpointServiceType = 'watchpoint';

/**
 * Lists the Watchpoint nodes advertised on the local network (spec DSK §10): listens for 3 s, then stops.
 * Each node becomes one entry with its site and node names from the TXT record; the URL uses the
 * advertised host name, else its first IPv4 address. Adding a found site still goes through the trust flow.
 */
export async function browseSites(
  createBonjour: () => BonjourLike,
  options: BrowseOptions = {},
): Promise<DiscoveredSite[]> {
  const found = new Map<string, DiscoveredSite>();
  let bonjour: BonjourLike;
  try {
    bonjour = createBonjour();
  } catch (error) {
    options.log?.(`mdns: cannot browse (${error instanceof Error ? error.message : 'error'})`);
    return [];
  }
  const browser = bonjour.find({ type: watchpointServiceType, protocol: 'tcp' }, (service) => {
    const site = toSite(service);
    if (site !== undefined && !found.has(site.url)) {
      found.set(site.url, site);
    }
  });
  await new Promise<void>((resolve) => {
    (options.timers ?? globalThis).setTimeout(resolve, options.durationMs ?? 3_000);
  });
  try {
    browser.stop();
  } finally {
    bonjour.destroy();
  }
  return [...found.values()].sort(
    (a, b) => (a.site ?? a.name).localeCompare(b.site ?? b.name) || a.url.localeCompare(b.url),
  );
}

function toSite(service: FoundService): DiscoveredSite | undefined {
  if (!Number.isInteger(service.port) || service.port <= 0 || service.port > 65_535) {
    return undefined;
  }
  const txt = service.txt ?? {};
  const host = hostOf(service);
  if (host === undefined) {
    return undefined;
  }
  const scheme = text(txt['tls']) === '0' ? 'http' : 'https';
  const defaultPort = scheme === 'https' ? 443 : 80;
  return {
    name: service.name,
    site: text(txt['site']),
    node: text(txt['node']),
    apiVersion: text(txt['v']),
    url: `${scheme}://${host}${service.port === defaultPort ? '' : `:${String(service.port)}`}`,
  };
}

const hostName = /^[A-Za-z0-9](?:[A-Za-z0-9-]{0,62})(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}))*\.?$/;
const ipv4 = /^(?:\d{1,3}\.){3}\d{1,3}$/;

function hostOf(service: FoundService): string | undefined {
  const host = service.host?.replace(/\.$/, '');
  if (host !== undefined && host !== '' && hostName.test(host)) {
    return host.toLowerCase();
  }
  return service.addresses?.find((address) => ipv4.test(address));
}

/** TXT values arrive as strings (or buffers in binary mode); anything else is ignored. */
function text(value: unknown): string | undefined {
  if (typeof value === 'string') {
    return value.slice(0, 200);
  }
  if (value instanceof Uint8Array) {
    return new TextDecoder().decode(value).slice(0, 200);
  }
  return undefined;
}
