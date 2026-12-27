import { readFileSync, readdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { attributesOf } from './attributes.ts';
import { compile } from './compile.ts';
import type { EvaluationContext, ExprObject } from './evaluator.ts';
import { parseIsoTimestamp } from './time.ts';
import type { DeviceTypeInfo, ExprType, ExpressionEnvironment, PropertyInfo } from './types.ts';
import { type Value, type WireValue, fromWire, valueToJson } from './values.ts';

// The conformance vectors shared with the C# implementation (spec EXP §9).
const vectorsDir = join(dirname(fileURLToPath(import.meta.url)), '../../../../../tests/expressions/vectors');
const DEFAULT_NOW = '2026-01-15T09:00:00.000Z';

type Json = null | boolean | number | bigint | string | Json[] | { [key: string]: Json };

interface Vector {
  id: string;
  env?: string;
  source: string;
  expected: 'bool' | 'any';
  context?: Record<string, Json>;
  type?: Json;
  ast?: string;
  diagnostics?: Json;
  result?: Json;
  evalError?: string;
}

/** JSON.parse that keeps integers beyond 2^53 exact (as bigint). */
function parseJson(text: string): unknown {
  return JSON.parse(text, (_key, value: unknown, context?: { source?: string }) =>
    typeof value === 'number' && !Number.isSafeInteger(value) && /^-?\d+$/.test(context?.source ?? '')
      ? BigInt(context?.source ?? '0')
      : value,
  );
}

interface FixtureType {
  lineage?: string[];
  capabilities: string[];
  properties: Record<string, PropertyInfo>;
  /** The parameter schema, as the service gives it. */
  attributes?: unknown;
}

interface Fixture {
  types?: Record<string, FixtureType>;
  device?: string[];
  refs?: Record<string, string[]>;
  variables?: Record<string, ExprType>;
  functions?: Record<string, { argumentCount: number; result: ExprType }>;
  calendars?: string[];
  attributesUnchecked?: boolean;
  unavailable?: string[];
}

function loadEnvironment(name: string): ExpressionEnvironment {
  const fixture = parseJson(readFileSync(join(vectorsDir, 'environments', `${name}.json`), 'utf8')) as Fixture;
  const types = fixture.types ?? {};
  const typesOf = (ids: string[] | undefined): DeviceTypeInfo[] =>
    (ids ?? []).map((id) => {
      const t = types[id];
      if (t === undefined) {
        throw new Error(`unknown type ${id}`);
      }
      return {
        id,
        capabilities: t.capabilities,
        properties: t.properties,
        attributes: attributesOf(t.attributes),
        lineage: t.lineage ?? [id],
      };
    });
  return {
    deviceTypes: typesOf(fixture.device),
    refs: Object.fromEntries(Object.entries(fixture.refs ?? {}).map(([k, ids]) => [k, typesOf(ids)])),
    variables: fixture.variables ?? {},
    functions: fixture.functions ?? {},
    knownCalendars: fixture.calendars ?? [],
    attributesUnchecked: fixture.attributesUnchecked ?? false,
    unavailable: fixture.unavailable ?? [],
  };
}

class VectorObject implements ExprObject {
  readonly members = new Map<string, Value>();
  readonly methods = new Map<string, Value>();

  getMember(path: string): Value | undefined {
    return this.members.get(path);
  }

  hasMember(path: string): boolean {
    const value = this.members.get(path);
    return value !== undefined && value.k !== 'null';
  }

  callMethod(name: string, args: readonly Value[]): Value | undefined {
    const first = args[0];
    return this.methods.get(`${name}\u0000${first?.k === 'str' ? first.v : ''}`);
  }
}

function buildContext(context: Record<string, Json> | undefined): EvaluationContext {
  const objects = new Map<string, VectorObject>();
  const object = (name: string): VectorObject => {
    let obj = objects.get(name);
    if (obj === undefined) {
      obj = new VectorObject();
      objects.set(name, obj);
    }
    return obj;
  };
  const calendars = new Set<string>();
  const functions = new Map<string, Value>();
  for (const [key, value] of Object.entries(context ?? {})) {
    if (key === 'now' || key === 'timeZone') {
      continue;
    }
    if (key === 'calendars') {
      for (const c of value as string[]) {
        calendars.add(c);
      }
    } else if (key === 'functions') {
      for (const [name, fn] of Object.entries(value as Record<string, WireValue>)) {
        functions.set(name, fromWire(fn));
      }
    } else if (key === 'methods') {
      const device = object('device');
      for (const [method, byArgument] of Object.entries(value as Record<string, Record<string, WireValue>>)) {
        for (const [argument, result] of Object.entries(byArgument)) {
          device.methods.set(`${method}\u0000${argument}`, fromWire(result));
        }
      }
    } else {
      const obj = object(key);
      for (const [member, memberValue] of Object.entries(value as Record<string, WireValue>)) {
        obj.members.set(member, fromWire(memberValue));
      }
    }
  }
  const now = parseIsoTimestamp(typeof context?.['now'] === 'string' ? context['now'] : DEFAULT_NOW);
  if (now === undefined) {
    throw new Error('bad now');
  }
  return {
    now,
    siteTimeZone: typeof context?.['timeZone'] === 'string' ? context['timeZone'] : 'UTC',
    getVariable: (name) => objects.get(name),
    inSchedule: (key) => calendars.has(key),
    callFunction: (name) => functions.get(name),
  };
}

function typeToJson(type: ExprType): Json {
  const out: Record<string, Json> = { kind: type.kind };
  if (type.itemType !== undefined) {
    out['itemType'] = typeToJson(type.itemType);
  }
  if (type.enumValues !== undefined && type.enumValues.length > 0) {
    out['enumValues'] = [...type.enumValues];
  }
  return out;
}

/** The outputs the C# runner writes, computed by this implementation. */
function run(vector: Vector, env: ExpressionEnvironment): Partial<Vector> {
  const compiled = compile(vector.source, env, vector.expected);
  const actual: Partial<Vector> = {};
  if (compiled.diagnostics.length > 0) {
    actual.diagnostics = compiled.diagnostics.map((d) => {
      const item: Record<string, Json> = { code: d.code, start: d.start, length: d.length };
      if (d.severity === 'warning') {
        item['severity'] = 'warning';
      }
      const feature = d.args['feature'];
      if (d.code !== 'expr.regex.unsupported' || feature === 'lookaround' || feature === 'backreference') {
        item['args'] = Object.fromEntries(
          Object.keys(d.args)
            .sort()
            .map((k) => [k, d.args[k] as Json]),
        );
      }
      return item;
    });
  }
  const expression = compiled.expression;
  if (!compiled.success || expression === undefined) {
    return actual;
  }
  actual.type = typeToJson(expression.resultType);
  actual.ast = expression.toAstJson();
  const result = expression.evaluate(buildContext(vector.context));
  if (result.errorCode !== undefined) {
    actual.evalError = result.errorCode;
  } else {
    actual.result = parseJson(valueToJson(result.value)) as Json;
  }
  return actual;
}

const files = readdirSync(vectorsDir)
  .filter((f) => f.endsWith('.json'))
  .sort();
const vectorsByFile = new Map(files.map((f) => [f, parseJson(readFileSync(join(vectorsDir, f), 'utf8')) as Vector[]]));
const environments = new Map<string, ExpressionEnvironment>();

describe('conformance vectors (spec EXP §9)', () => {
  it('EXP-C-001 has at least 400 vectors with unique ids', () => {
    const ids = [...vectorsByFile.values()].flat().map((v) => v.id);
    expect(ids.length).toBeGreaterThanOrEqual(400);
    expect(new Set(ids).size).toBe(ids.length);
  });

  for (const [file, vectors] of vectorsByFile) {
    it(`EXP-C-001 all vectors of ${file} pass`, () => {
      const failures: string[] = [];
      for (const vector of vectors) {
        const envName = vector.env ?? 'empty';
        let env = environments.get(envName);
        if (env === undefined) {
          env = loadEnvironment(envName);
          environments.set(envName, env);
        }
        const actual = run(vector, env);
        for (const key of ['type', 'ast', 'diagnostics', 'result', 'evalError'] as const) {
          try {
            expect(actual[key]).toEqual(vector[key]);
          } catch {
            const show = (x: unknown): string =>
              JSON.stringify(x, (_k, v: unknown) => (typeof v === 'bigint' ? `${v}n` : v)) ?? 'none';
            failures.push(
              `${vector.id} ${JSON.stringify(vector.source).slice(0, 80)} ${key}: expected ${show(vector[key])}, got ${show(actual[key])}`,
            );
          }
        }
      }
      expect(failures).toEqual([]);
    });
  }

  // Checking less never changes what an expression gives: something stored goes on that way (EXP §4.5).
  it('EXP-U-064 an expression gives the same with its attributes unchecked', () => {
    const compiling = [...vectorsByFile.values()].flat().filter((v) => v.ast !== undefined);
    expect(compiling.length).toBeGreaterThanOrEqual(400);
    const given = ({ ast, result, evalError }: Partial<Vector>): Record<string, unknown> => ({
      ast,
      result,
      evalError,
    });
    for (const vector of compiling) {
      const env = { ...loadEnvironment(vector.env ?? 'empty'), attributesUnchecked: true };
      expect({ id: vector.id, ...given(run(vector, env)) }).toEqual({ id: vector.id, ...given(vector) });
    }
  });
});
