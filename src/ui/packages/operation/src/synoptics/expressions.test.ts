import { toView } from '@watchpoint/live';
import type { DeviceState } from '@watchpoint/model';
import { describe, expect, it } from 'vitest';
import type { TypeDefinition } from '../shared/typeInfo.ts';
import { lookOf } from './appearance.ts';
import { createEvaluator } from './expressions.ts';

const type: TypeDefinition = {
  ref: { id: 'ac.sensor', version: '1.0.0' },
  category: 'x',
  lineage: [],
  capabilities: { measurement: {} },
  properties: { 'measurement.value': { valueType: 'decimal' } },
  events: {},
  attributes: { type: 'object', properties: { max: { type: 'number' } } },
};

const device = (value: string | null, quality = 'good') =>
  toView({
    id: 'd',
    displayName: 'Sensor',
    typeId: 'ac.sensor',
    overall: 'normal',
    serverUnavailable: false,
    health: { connectivity: 'online' },
    properties: value === null ? {} : { 'measurement.value': { value: { k: 'dec', v: value }, quality } },
  } as unknown as DeviceState);

describe('expressions of a plan', () => {
  const evaluate = createEvaluator();
  const run = (source: string, of: ReturnType<typeof device> | undefined) =>
    evaluate({ device: of, type, now: 0, siteTimeZone: 'UTC' })(source);
  const hot = 'device.measurement.value > 30';

  it('SYN-U-029 evaluates an expression over the live values of the element’s device', () => {
    expect(run(hot, device('31'))).toBe(true);
    expect(run(hot, device('3'))).toBe(false);
    expect(run('device.overall == "normal" && device.name == "Sensor"', device('1'))).toBe(true);
  });

  it('SYN-U-029 cannot say a condition about what is not known or not current', () => {
    expect(run(hot, undefined)).toBeUndefined();
    expect(run(hot, device(null))).toBeUndefined();
    expect(run(hot, device('99', 'stale'))).toBeUndefined();
    expect(run(`!(${hot})`, device(null))).toBeUndefined();
  });

  it('SYN-U-030 flags an expression that is wrong or fails, and the element is drawn without the rule', () => {
    for (const source of ['device.nothing.here', 'device.measurement.value / 0 > 1', '(']) {
      const rules = { appearance: [{ when: { expression: source }, badge: 'x' }], visibleWhen: undefined };
      const look = lookOf(
        rules,
        { state: 'normal', property: () => undefined },
        evaluate({ device: device('1'), type, now: 0, siteTimeZone: 'UTC' }),
      );
      expect([source, look.failed, look.badge]).toEqual([source, true, undefined]);
    }
  });

  it('SYN-U-188 goes on with a stored expression that takes an attribute for a text, and takes its real type too', () => {
    expect(run('device.overall == "normal" || device.attributes.max == "3"', device('1'))).toBe(true);
    expect(run('device.overall == "normal" || device.attributes.max > 3', device('1'))).toBe(true);
    expect(() => run('device.overall == "normal" || device.attributes.max > "a" + 1', device('1'))).toThrow();
  });
});
