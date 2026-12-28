import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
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

/** `tests/expressions/devices/members.json`; `plan`: what a plan gives when that is not `result`. */
interface DeviceVectors {
  types: Record<
    string,
    {
      lineage: string[];
      capabilities: string[];
      properties: Record<string, { valueType: string; enumValues?: string[] }>;
      attributes?: unknown;
    }
  >;
  devices: Record<
    string,
    {
      type: string;
      state: {
        properties: Record<string, { value: unknown; quality: string; receivedSecondsAgo: number }>;
        serverUnavailable?: boolean;
        connectivity?: string;
        faults?: string[];
      } | null;
    }
  >;
  vectors: { id: string; device: string; source: string; result: boolean; plan?: 'refused' | 'undecided' }[];
}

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

  it('SYN-U-194 gives what the shared device vectors say, as rules and flows of the service do', () => {
    const file = JSON.parse(
      readFileSync(
        join(dirname(fileURLToPath(import.meta.url)), '../../../../../../tests/expressions/devices/members.json'),
        'utf8',
      ),
    ) as DeviceVectors;
    const now = Date.UTC(2026, 0, 15, 9);
    const got = file.vectors.map((v) => {
      const { type: id, state } = file.devices[v.device] ?? { type: '', state: null };
      const of = file.types[id];
      if (of === undefined) {
        throw new Error(v.device);
      }
      const definition: TypeDefinition = {
        ...type,
        ref: { id, version: '1.0.0' },
        lineage: of.lineage.map((t) => ({ id: t, version: '1.0.0' })),
        capabilities: Object.fromEntries(of.capabilities.map((c) => [c, {}])),
        properties: Object.fromEntries(
          Object.entries(of.properties).map(([path, p]) => [
            path,
            { valueType: p.valueType, enumValues: (p.enumValues ?? []).map((code) => ({ code })) },
          ]),
        ),
        attributes: of.attributes,
      };
      const properties = Object.fromEntries(
        Object.entries(state?.properties ?? {}).map(([path, p]) => [
          path,
          {
            value: p.value,
            quality: p.quality,
            receivedTime: new Date(now - p.receivedSecondsAgo * 1000).toISOString(),
          },
        ]),
      );
      const view =
        state === null
          ? undefined
          : toView({
              ...device(null),
              displayName: 'Main',
              typeId: id,
              serverUnavailable: state.serverUnavailable ?? false,
              health: { connectivity: state.connectivity ?? 'online', faults: state.faults ?? [] },
              properties,
            } as unknown as DeviceState);
      try {
        const result = evaluate({ device: view, type: definition, now, siteTimeZone: 'UTC' })(v.source);
        return [v.id, result ?? 'undecided'];
      } catch {
        return [v.id, 'refused'];
      }
    });
    expect(got).toEqual(file.vectors.map((v) => [v.id, v.plan ?? v.result]));
  });

  it('SYN-U-188 goes on with a stored expression that takes an attribute for a text, and takes its real type too', () => {
    expect(run('device.overall == "normal" || device.attributes.max == "3"', device('1'))).toBe(true);
    expect(run('device.overall == "normal" || device.attributes.max > 3', device('1'))).toBe(true);
    expect(() => run('device.overall == "normal" || device.attributes.max > "a" + 1', device('1'))).toThrow();
  });
});
