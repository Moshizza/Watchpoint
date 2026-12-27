import {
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

/** The members of `device` that are no capability (EXP §4.5). */
const MEMBERS = new Set(['overall', 'attributes', 'tags', 'location', 'type', 'name', 'maintenance', 'enabled']);

/** `missing` is told of what is asked and not known here; the evaluator takes what follows for a failure. */
function objectOf(device: DeviceStateView, type: TypeDefinition, missing: () => Value): ExprObject {
  const read = (path: string): Value => {
    switch (path) {
      case 'overall':
        return text(device.overall);
      case 'type':
        return text(device.typeId);
      case 'name':
        return text(device.displayName ?? '');
    }
    const quality = device.effectiveQuality(path);
    const value = device.properties[path]?.value;
    if (value === null || value === undefined || (quality !== 'good' && quality !== 'uncertain')) {
      return missing();
    }
    return fromWire(value as WireValue);
  };
  return {
    getMember: read,
    // Whether the type has a capability is known without a value.
    hasMember: (path) =>
      path.includes('.') || MEMBERS.has(path) ? read(path).k !== 'null' : Object.hasOwn(type.capabilities, path),
    callMethod: (name, args) => {
      const [path] = args;
      if (name === 'quality' && path?.k === 'str') {
        return text(device.effectiveQuality(path.v));
      }
      return missing();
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
        getVariable: (name) => (name === 'device' ? objectOf(device, type, missing) : undefined),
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
