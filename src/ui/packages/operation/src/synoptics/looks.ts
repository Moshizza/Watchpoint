import type { AggregateCounts, DeviceStateView } from '@watchpoint/live';
import { formatWpValue, worstState, type OverallState, type WpValue } from '@watchpoint/model';
import { lookOf, type Evaluate, type Known, type Scalar } from './appearance.ts';
import type { DrawItem } from './drawList.ts';
import type { Trend } from './series.ts';

/** How one item is drawn now. */
export interface LiveLook {
  /** `unknown` also while nothing is known: never `normal` for lack of data. */
  readonly state: OverallState;
  readonly fill: string | undefined;
  readonly stroke: string | undefined;
  readonly badge: string | undefined;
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

/** The worst of the states; a calm one is not said while some are not known. */
function together(states: readonly OverallState[]): OverallState {
  const worst = worstState(states);
  return calm.has(worst) && states.includes('unknown') ? 'unknown' : worst;
}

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
    // A device that cannot be reached is not calm, whatever it last said.
    let state: OverallState = own?.overall ?? 'unknown';
    if (own?.isStale === true && calm.has(state)) {
      state = 'unknown';
    }
    let text: string | undefined;
    let noReading = false;
    if (item.members.length > 0) {
      state = together(item.members.map((m) => device(m)?.overall ?? 'unknown'));
    } else if (item.location !== undefined) {
      const counts = data.connected ? data.counts.get(item.location) : undefined;
      if (counts !== undefined) {
        const present = Object.entries(counts.byState).filter(([, n]) => n > 0);
        state = together(present.map(([name]) => name as OverallState));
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
      text =
        value === undefined
          ? '—'
          : `${prefix}${formatWpValue(value, decimals === undefined ? undefined : { decimals }, data.culture)}${suffix}`;
    }
    const known: Known | undefined =
      own === undefined && state === 'unknown'
        ? undefined
        : { state, property: (path) => (own === undefined ? undefined : scalar(current(own, path))) };
    const look = lookOf(item, known, evaluate(item));
    looks.set(item.id, {
      state,
      fill: look.fill,
      stroke: look.stroke,
      badge: look.badge,
      blink: look.blink,
      visible: look.visible,
      symbol: item.symbol ?? own?.typeId,
      text,
      noReading,
      trend: data.connected ? data.trends?.get(item.id) : undefined,
    });
  }
  return looks;
}
