import { decode } from '@msgpack/msgpack';
import type { DeviceState, HealthState, PropertyState, WpValue } from '@watchpoint/model';
import { parseWpValue } from '@watchpoint/model';

// The server serialises the items of a snapshot or delta as a MessagePack array of positional arrays (`[Key(n)]`
// records, spec API §8.3). These decoders turn them into plain objects.

type Raw = readonly unknown[];

export function decodeItems(bytes: Uint8Array): Raw[] {
  const decoded = decode(bytes);
  return Array.isArray(decoded) ? (decoded as Raw[]) : [];
}

/** A topic whose item is one field of JSON, the shape REST returns (`events`, `health`, `drafts`). */
export function decodeJsonItem<T>(raw: Raw): T {
  return JSON.parse(raw[0] as string) as T;
}

/** `DateTimeOffset` arrives as `[instant, offsetMinutes]`; a plain timestamp as a `Date`. */
export function isoOf(value: unknown): string | null {
  const instant = Array.isArray(value) ? (value[0] as unknown) : value;
  return instant instanceof Date ? instant.toISOString() : null;
}

function text(value: unknown): string {
  return typeof value === 'string' ? value : '';
}

function maybeText(value: unknown): string | null {
  return typeof value === 'string' ? value : null;
}

function num(value: unknown): number {
  return typeof value === 'number' ? value : typeof value === 'bigint' ? Number(value) : 0;
}

function property(raw: Raw): PropertyState {
  const json = maybeText(raw[0]);
  let value: WpValue | null = null;
  if (json !== null) {
    try {
      value = parseWpValue(json);
    } catch {
      value = null;
    }
  }
  return {
    value,
    quality: text(raw[1]) as PropertyState['quality'],
    sourceTime: isoOf(raw[2]),
    receivedTime: isoOf(raw[3]),
    lastSeen: isoOf(raw[4]),
    sequence: num(raw[5]),
  };
}

function properties(raw: unknown): Record<string, PropertyState> {
  const result: Record<string, PropertyState> = {};
  if (raw instanceof Map) {
    for (const [path, item] of raw as Map<string, Raw>) {
      result[path] = property(item);
    }
  } else if (raw !== null && typeof raw === 'object') {
    for (const [path, item] of Object.entries(raw)) {
      result[path] = property(item as Raw);
    }
  }
  return result;
}

function health(raw: unknown): HealthState {
  const r = (Array.isArray(raw) ? raw : []) as Raw;
  return {
    connectivity: text(r[0]) as HealthState['connectivity'],
    faults: Array.isArray(r[1]) ? (r[1] as string[]) : [],
    reason: maybeText(r[2]),
    lastContact: isoOf(r[3]),
    since: isoOf(r[4]),
  };
}

export function decodeDeviceState(raw: Raw): DeviceState {
  return {
    id: text(raw[0]),
    displayName: maybeText(raw[1]),
    kind: text(raw[2]),
    typeId: text(raw[3]),
    typeVersion: text(raw[4]),
    overall: text(raw[5]) as DeviceState['overall'],
    underlying: text(raw[6]) as DeviceState['underlying'],
    cause: maybeText(raw[7]),
    serverUnavailable: raw[8] === true,
    health: health(raw[9]),
    properties: properties(raw[10]),
    sequence: num(raw[11]),
    updatedAt: isoOf(raw[12]) ?? '',
  };
}

/** What changed on one device (spec API §8.5 `devices`): only the changed properties are present. */
export interface DeviceDelta {
  readonly id: string;
  readonly seq: number;
  readonly changed: Readonly<Record<string, PropertyState>>;
  readonly health: HealthState | null;
  readonly overall: DeviceState['overall'] | null;
  readonly serverUnavailable: boolean | null;
  /** When the state last changed; null from a node of an older version. */
  readonly updatedAt: string | null;
}

export function decodeDeviceDelta(raw: Raw): DeviceDelta {
  return {
    id: text(raw[0]),
    seq: num(raw[1]),
    changed: properties(raw[2]),
    health: raw[3] === null || raw[3] === undefined ? null : health(raw[3]),
    overall: maybeText(raw[4]) as DeviceDelta['overall'],
    serverUnavailable: typeof raw[5] === 'boolean' ? raw[5] : null,
    updatedAt: isoOf(raw[6]),
  };
}

/** Counts of devices by overall state for a location or other scope. */
export interface AggregateCounts {
  readonly kind: string;
  readonly scopeId: string;
  readonly total: number;
  readonly byState: Readonly<Record<string, number>>;
}

export function decodeAggregate(raw: Raw): AggregateCounts {
  const byState: Record<string, number> = {};
  const source = raw[3];
  const entries = source instanceof Map ? [...(source as Map<string, number>)] : source ? Object.entries(source) : [];
  for (const [state, count] of entries) {
    byState[state] = num(count);
  }
  return { kind: text(raw[0]), scopeId: text(raw[1]), total: num(raw[2]), byState };
}
