import {
  bool,
  compile,
  fromWire,
  NULL,
  type CompiledExpression,
  type ExprObject,
  type Value,
  type WireValue,
} from '@watchpoint/expressions';
import type { DeviceStateView } from '@watchpoint/live';
import type { TypeDefinition } from '../shared/typeInfo.ts';
import { typeInfoOf } from '../shared/typeInfo.ts';
import type { Evaluate } from './appearance.ts';

const text = (v: string): Value => fromWire({ k: 'str', v });

/** Durations count 100 ns. */
const TICKS_PER_MS = 10_000n;

/** What the browser does not know of a device; the service refuses it in a new plan (EXP §4.5), a stored one may have it. */
const NOT_HERE = new Set(['attributes', 'tags', 'location', 'maintenance', 'enabled']);

/**
 * The device as expressions see it, with the answers rules and flows of the service give (`tests/expressions/devices`).
 * `missing` is told of what is asked and not known here; the evaluator takes what follows for a failure.
 */
function objectOf(device: DeviceStateView, type: TypeDefinition, now: number, missing: () => Value): ExprObject {
  const read = (path: string): Value => {
    switch (path) {
      case 'overall':
        return text(device.overall);
      case 'type':
        return text(device.typeId);
      case 'name':
        return text(device.displayName ?? '');
      case 'health.connectivity':
        return text(device.health.connectivity);
      case 'health.faults':
        return { k: 'list', v: device.health.faults.map(text) };
    }
    // A value that is not current says nothing: the plan shows the element as not known.
    const quality = device.effectiveQuality(path);
    const value = device.properties[path]?.value;
    if (value === null || value === undefined || (quality !== 'good' && quality !== 'uncertain')) {
      return missing();
    }
    return fromWire(value as WireValue);
  };
  const has = (path: string): boolean => {
    if (NOT_HERE.has(path.split('.')[0] ?? '')) {
      missing();
      return false;
    }
    return (
      ['overall', 'type', 'name', 'health.connectivity', 'health.faults'].includes(path) ||
      Object.hasOwn(type.capabilities, path) ||
      (device.properties[path]?.value ?? null) !== null
    );
  };
  return {
    getMember: read,
    hasMember: has,
    callMethod: (name, args) => {
      const [first] = args;
      if (args.length !== 1 || first?.k !== 'str') {
        return missing();
      }
      const property = device.properties[first.v];
      switch (name) {
        case 'isA':
          return bool(type.ref.id === first.v || type.lineage.some((t) => t.id === first.v));
        case 'quality':
          return property === undefined ? NULL : text(device.serverUnavailable ? 'stale' : property.quality);
        case 'changedAgo': {
          const received = property?.receivedTime ?? null;
          return received === null
            ? NULL
            : { k: 'dur', v: BigInt(Math.max(0, now - Date.parse(received))) * TICKS_PER_MS };
        }
        default:
          return missing();
      }
    },
  };
}

export interface ExpressionSources {
  /** The device's state; absent while unknown. */
  readonly device: DeviceStateView | undefined;
  /** Its type's definition; absent while not read. */
  readonly type: TypeDefinition | undefined;
  readonly now: number;
  readonly siteTimeZone: string;
}

/**
 * The evaluator of an element's conditions (spec SYN §4.2). An expression that does not compile or fails throws (the
 * rule is passed over and flagged); one that asks for something not known gives `undefined`.
 */
export function createEvaluator() {
  const compiled = new Map<string, CompiledExpression | undefined>();
  return (sources: ExpressionSources): Evaluate =>
    (source) => {
      const { device, type } = sources;
      if (device === undefined || type === undefined) {
        return undefined;
      }
      const key = `${type.ref.id}@${type.ref.version} ${source}`;
      if (!compiled.has(key)) {
        // A stored plan goes on as it was when an attribute does not fit any more (EXP §4.5); the service reports it.
        const deviceTypes = [typeInfoOf(type)];
        compiled.set(
          key,
          compile(source, { deviceTypes }, 'bool').expression ??
            compile(source, { deviceTypes, attributesUnchecked: true }, 'bool').expression,
        );
      }
      const expression = compiled.get(key);
      if (expression === undefined) {
        throw new Error('expression does not compile');
      }
      // What is not known is not false: a condition that asked for it cannot be said at all.
      let asked = false;
      const missing = (): Value => {
        asked = true;
        return NULL;
      };
      const result = expression.evaluate({
        now: sources.now,
        siteTimeZone: sources.siteTimeZone,
        getVariable: (name) => (name === 'device' ? objectOf(device, type, sources.now, missing) : undefined),
        inSchedule: () => {
          asked = true;
          return false;
        },
      });
      if (asked) {
        return undefined;
      }
      if (result.errorCode !== undefined) {
        throw new Error(result.errorCode);
      }
      return result.value.k === 'bool' ? result.value.v : undefined;
    };
}
