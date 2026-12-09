// The event journal shapes of `GET /api/v1/events` and of the `events` live topic (spec EVT §8–§9).

export type EventSeverity = 'unknown' | 'normal' | 'normalActive' | 'warning' | 'offline' | 'fault' | 'alarm';

export const severities: readonly EventSeverity[] = ['normal', 'normalActive', 'warning', 'offline', 'fault', 'alarm'];

export const categories = ['device', 'health', 'system', 'operator'] as const;

export interface EventSourceDto {
  entityId: string;
  isServer: boolean;
  displayName: string | null;
  typeId: string | null;
  locationId: string | null;
  locationNames: string[];
  serverId: string | null;
  tagKeys: string[];
}

/** One journal event (the REST DTO; the live item carries the same JSON). */
export interface JournalEventDto {
  id: string;
  sequence: number;
  kind: string;
  category: string;
  severity: EventSeverity;
  sourceTime: string | null;
  receivedTime: string;
  source: EventSourceDto | null;
  origin: string;
  originId: string | null;
  /** WP values `{ k, v }` by field. */
  payload: Record<string, unknown>;
  title: { key: string; args: Record<string, unknown> };
  /** The server replaced the personal fields (no `operate.personalData.view`). */
  masked: boolean;
  personalDataFields: string[];
}

/** Filters of the journal (UIO §11); arrays hold ids or event paths. */
export interface EventFilters {
  text?: string;
  category?: string[];
  kind?: string[];
  minSeverity?: EventSeverity;
  location?: string[];
  server?: string[];
  entity?: string[];
  tag?: string[];
  /** Person reference; needs `operate.personalData.view`. */
  person?: string;
  operator?: string;
}

/** `EventLiveItem` = `[id, receivedTime, eventJson]`. */
export function decodeEventLiveItem(raw: readonly unknown[]): JournalEventDto {
  return JSON.parse(typeof raw[2] === 'string' ? raw[2] : '{}') as JournalEventDto;
}

function nonEmpty(list: string[] | undefined): string[] | undefined {
  const cleaned = (list ?? []).map((s) => s.trim()).filter((s) => s !== '');
  return cleaned.length === 0 ? undefined : cleaned;
}

/** Query parameters of `GET /api/v1/events` (lists comma-separated, spec EVT §9). */
export function historyQuery(filters: EventFilters, from: string, to: string): Record<string, string> {
  const query: Record<string, string> = { from, to };
  const lists: (keyof EventFilters)[] = ['category', 'kind', 'location', 'server', 'entity', 'tag'];
  for (const name of lists) {
    const values = nonEmpty(filters[name] as string[] | undefined);
    if (values !== undefined) {
      query[name] = values.join(',');
    }
  }
  for (const name of ['minSeverity', 'person', 'operator', 'text'] as const) {
    const value = filters[name]?.trim();
    if (value !== undefined && value !== '') {
      query[name] = value;
    }
  }
  return query;
}

/** Filter of the `events` topic: only the fields the live matcher supports (EVT §11 as built). */
export function liveFilter(filters: EventFilters): Record<string, unknown> {
  const filter: Record<string, unknown> = {};
  for (const name of ['category', 'kind', 'location', 'server', 'entity'] as const) {
    const values = nonEmpty(filters[name]);
    if (values !== undefined) {
      filter[name] = values;
    }
  }
  if (filters.minSeverity !== undefined) {
    filter['minSeverity'] = filters.minSeverity;
  }
  return filter;
}

/** Filters that only history can apply (UIO shows them disabled in live mode). */
export const historyOnlyFilters: readonly (keyof EventFilters)[] = ['text', 'tag', 'person', 'operator'];

/** `{ k, v }` → `v`; other values as they are. */
export function unwrap(value: unknown): unknown {
  return value !== null && typeof value === 'object' && 'v' in value ? (value as { v: unknown }).v : value;
}

/** Unwrapped title arguments, ready for ICU formatting. */
export function titleArgs(event: JournalEventDto): Record<string, unknown> {
  const args: Record<string, unknown> = {};
  for (const [name, value] of Object.entries(event.title.args)) {
    args[name] = unwrap(value);
  }
  return args;
}
