import type { AggregateCounts, DeviceStateView } from '@watchpoint/live';
import { formatWpValue, worstState, type OverallState, type WpValue } from '@watchpoint/model';
import { lookOf, type Evaluate, type Known, type Scalar } from './appearance.ts';
import type { DrawItem } from './drawList.ts';
import { levelOf, type Level } from './levels.ts';
import type { Trend } from './series.ts';

/** How one item is drawn now. */
export interface LiveLook {
  /** `unknown` also while nothing is known: never `normal` for lack of data. */
  readonly state: OverallState;
  readonly fill: string | undefined;
  readonly stroke: string | undefined;
  readonly badge: string | undefined;
  /** Of a device: what stands in place of its symbol. */
  readonly icon?: string | undefined;
  readonly blink: boolean;
  readonly visible: boolean;
  /** Of a device: the symbol of its element, else of its type. */
  readonly symbol: string | undefined;
  /** The reading of a value, or the counts of a zone. */
  readonly text: string | undefined;
  /** Of a value: there is no current reading (unknown, bad or stale). */
  readonly noReading: boolean;
  /** Of a sparkline: its line, when the server gives its history. */
  readonly trend?: Trend | undefined;
  /** Of a gauge and a bar: how far it is filled; nothing without a reading that is a number. */
  readonly level?: Level | undefined;
}

export interface LiveData {
  readonly devices: ReadonlyMap<string, DeviceStateView>;
  /** By location id. */
  readonly counts: ReadonlyMap<string, AggregateCounts>;
  /** False while the live connection is down: nothing that was received is current. */
  readonly connected: boolean;
  /** By item id. */
  readonly trends?: ReadonlyMap<string, Trend>;
  readonly culture: string;
  /** A count with its word: "3 alarms". */
  readonly counted: (state: 'alarm' | 'fault', count: number) => string;
}

const scalar = (value: WpValue | null | undefined): Scalar | undefined => {
  switch (value?.k) {
    case 'bool':
    case 'int':
    case 'enum':
    case 'str':
      return value.v;
    case 'dec':
      return Number(value.v);
    default:
      return undefined;
  }
};

/** The value of a property that is current; `undefined` for a bad or stale one. */
function current(device: DeviceStateView, path: string): WpValue | undefined {
  const quality = device.effectiveQuality(path);
  return quality === 'good' || quality === 'uncertain' ? (device.properties[path]?.value ?? undefined) : undefined;
}

const calm: ReadonlySet<OverallState> = new Set(['normal', 'normalActive']);

/** The state a device is shown in. One that cannot be reached is not calm, whatever it last said. */
function stateOf(own: DeviceStateView | undefined): OverallState {
  const state = own?.overall ?? 'unknown';
  return own?.isStale === true && calm.has(state) ? 'unknown' : state;
}

/** What rules may ask of a device. */
export const knownOf = (own: DeviceStateView | undefined, state = stateOf(own)): Known | undefined =>
  own === undefined && state === 'unknown'
    ? undefined
    : { state, property: (path) => (own === undefined ? undefined : scalar(current(own, path))) };

/** The looks of the items that live data drives, by item id. */
export function looksOf(
  items: readonly DrawItem[],
  data: LiveData,
  evaluate: (item: DrawItem) => Evaluate = () => () => undefined,
): Map<string, LiveLook> {
  const looks = new Map<string, LiveLook>();
  const device = (id: string | undefined) => (data.connected && id !== undefined ? data.devices.get(id) : undefined);
  for (const item of items) {
    const driven =
      item.device !== undefined ||
      item.location !== undefined ||
      item.members.length > 0 ||
      item.appearance !== undefined ||
      item.visibleWhen !== undefined;
    if (!driven) {
      continue;
    }
    const own = device(item.device);
    let state = stateOf(own);
    let text: string | undefined;
    let noReading = false;
    let level: Level | undefined;
    if (item.members.length > 0) {
      state = worstState(item.members.map((m) => device(m)?.overall ?? 'unknown'));
    } else if (item.location !== undefined) {
      const counts = data.connected ? data.counts.get(item.location) : undefined;
      if (counts !== undefined) {
        const present = Object.entries(counts.byState).filter(([, n]) => n > 0);
        state = worstState(present.map(([name]) => name));
        // Each number says what it counts.
        text = present
          .flatMap(([name, n]) => (name === 'alarm' || name === 'fault' ? [data.counted(name, n)] : []))
          .join(', ');
      }
    }
    if (item.value !== undefined) {
      const { property, decimals, prefix, suffix } = item.value;
      const value = own === undefined ? undefined : current(own, property);
      // No current reading is a dash, never a zero or the last number.
      noReading = value === undefined;
      level = item.range === undefined ? undefined : levelOf(item.range, scalar(value));
      text =
        value === undefined
          ? '—'
          : `${prefix}${formatWpValue(value, decimals === undefined ? undefined : { decimals }, data.culture)}${suffix}`;
    }
    const look = lookOf(item, knownOf(own, state), evaluate(item));
    looks.set(item.id, {
      state,
      fill: look.fill,
      stroke: look.stroke,
      badge: look.badge,
      icon: look.icon,
      blink: look.blink,
      visible: look.visible,
      symbol: item.symbol ?? own?.typeId,
      text,
      noReading,
      level,
      trend: data.connected ? data.trends?.get(item.id) : undefined,
    });
  }
  return looks;
}
