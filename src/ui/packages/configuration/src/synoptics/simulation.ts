import { toView, type AggregateCounts, type DeviceStateView } from '@watchpoint/live';
import type { TypeDefinition } from '@watchpoint/operation';
import { isRecord, records, str, type DrawItem, type LiveData } from '@watchpoint/operation/synoptics';
import { numberFrom } from './numbers.ts';

export type OverallState = DeviceStateView['overall'];
type PropertyState = DeviceStateView['properties'][string];
type WpValue = NonNullable<PropertyState['value']>;

/** What is known of a device on the plan apart from its state: the simulation takes nothing else from what is real. */
export interface Known {
  readonly id: string;
  readonly name: string;
  readonly typeId: string;
  readonly typeVersion: string;
}

export const scenarios = ['normal', 'alarm', 'offline', 'fire'] as const;
export type Scenario = (typeof scenarios)[number];

/** What somebody invents; it is kept nowhere. */
export interface Invented {
  readonly scenario: Scenario;
  /** States set by hand, by device or by location of a zone. */
  readonly states: ReadonlyMap<string, OverallState>;
  /** As it is written, by device and property. */
  readonly values: ReadonlyMap<string, ReadonlyMap<string, string>>;
}
export const atFirst: Invented = { scenario: 'normal', states: new Map(), values: new Map() };

type Types = ReadonlyMap<string, TypeDefinition>;
/** Two versions of a type may differ. */
export const typeKey = ({ typeId, typeVersion }: Pick<Known, 'typeId' | 'typeVersion'>) =>
  `${encodeURIComponent(typeId)}/versions/${encodeURIComponent(typeVersion)}`;

export const isFire = (device: Known, types: Types) => types.get(typeKey(device))?.category === 'fire';

/** The property as a person can write it; there is no field for the other kinds. */
export function valueOf(text: string, valueType: string | undefined): WpValue | undefined {
  switch (valueType) {
    case 'boolean':
      return text === '' ? undefined : { k: 'bool', v: text === 'true' };
    case 'enum':
      return text === '' ? undefined : { k: 'enum', v: text };
    case 'string':
      return text === '' ? undefined : { k: 'str', v: text };
    case 'integer':
    case 'decimal': {
      const number = numberFrom(text);
      return number === undefined || (valueType === 'integer' && !Number.isInteger(number))
        ? undefined
        : valueType === 'integer'
          ? { k: 'int', v: number }
          : { k: 'dec', v: String(number) };
    }
    default:
      return undefined;
  }
}
const writable = new Set(['boolean', 'enum', 'string', 'integer', 'decimal']);

/** The conditions of an element: of its rules, and of when it is shown. */
const conditionsOf = (item: DrawItem) => [
  ...records(item.appearance).map((rule) => (rule as Readonly<Record<string, unknown>>)['when']),
  item.visibleWhen,
];

/** The properties of a device that change something on the plan, in the order of its type. */
export function usedProperties(items: readonly DrawItem[], device: string, type: TypeDefinition | undefined): string[] {
  const own = items.filter((item) => item.device === device);
  const named = new Set(own.flatMap((item) => (item.value === undefined ? [] : [item.value.property])));
  const written: string[] = [];
  for (const when of own.flatMap(conditionsOf)) {
    if (isRecord(when)) {
      const { property, expression } = when as Readonly<Record<string, unknown>>;
      named.add(str(property) ?? '');
      written.push(str(expression) ?? '');
    }
  }
  return Object.entries(type?.properties ?? {}).flatMap(([path, { valueType }]) =>
    writable.has(valueType) &&
    (named.has(path) || written.some((text) => new RegExp(`\\b${path.replace('.', '\\s*\\.\\s*')}\\b`).test(text)))
      ? [path]
      : [],
  );
}

/** The state a scenario gives, unless somebody set one. */
export const stateIn = (invented: Invented, id: string, isOfFire: boolean): OverallState =>
  invented.states.get(id) ??
  (invented.scenario === 'fire' ? (isOfFire ? 'alarm' : 'normal') : (invented.scenario satisfies OverallState));

const never = '1970-01-01T00:00:00Z';

function viewOf(device: Known, overall: OverallState, properties: Record<string, PropertyState>): DeviceStateView {
  return toView({
    id: device.id,
    displayName: device.name,
    kind: 'device',
    typeId: device.typeId,
    typeVersion: device.typeVersion,
    overall,
    underlying: overall,
    cause: null,
    serverUnavailable: false,
    // As for a real one: what it said before is not current while it cannot be reached.
    health: {
      connectivity: overall === 'offline' ? 'offline' : 'online',
      faults: [],
      reason: null,
      lastContact: null,
      since: null,
    },
    properties,
    sequence: 0,
    updatedAt: never,
  });
}

/**
 * The invented states in the form of the live ones, so that the viewer's own code draws them. It asks nobody: a device that
 * is not among `known` stays unknown, as it is without the simulation.
 */
export function simulated(
  items: readonly DrawItem[],
  known: readonly Known[],
  types: Types,
  invented: Invented,
  words: Pick<LiveData, 'culture' | 'counted'>,
): LiveData {
  const devices = new Map(
    known.map((device) => {
      const type = types.get(typeKey(device));
      const properties = Object.fromEntries(
        [...(invented.values.get(device.id) ?? [])].flatMap(([path, text]): [string, PropertyState][] => {
          const value = valueOf(text, type?.properties[path]?.valueType);
          return value === undefined
            ? []
            : [[path, { value, quality: 'good', sourceTime: null, receivedTime: null, lastSeen: null, sequence: 0 }]];
        }),
      );
      return [device.id, viewOf(device, stateIn(invented, device.id, isFire(device, types)), properties)];
    }),
  );
  const counts = new Map(
    items.flatMap(({ location }): [string, AggregateCounts][] =>
      location === undefined
        ? []
        : [
            [
              location,
              { kind: 'location', scopeId: location, total: 1, byState: { [stateIn(invented, location, false)]: 1 } },
            ],
          ],
    ),
  );
  return { devices, counts, connected: true, ...words };
}
