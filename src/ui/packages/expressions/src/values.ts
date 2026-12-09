import type { WpValue } from '@watchpoint/model';
import { Decimal } from './decimal.ts';
import { formatDuration, formatTimestamp, parseIsoTimestamp, parseWireDuration } from './time.ts';

/**
 * A value during evaluation: the `WpValue` kinds with exact representations (64-bit integers as
 * bigint, decimals as {@link Decimal}, instants as epoch ms, durations as 100 ns ticks).
 */
export type Value =
  | { readonly k: 'null' }
  | { readonly k: 'bool'; readonly v: boolean }
  | { readonly k: 'int'; readonly v: bigint }
  | { readonly k: 'dec'; readonly v: Decimal }
  | { readonly k: 'enum'; readonly v: string }
  | { readonly k: 'str'; readonly v: string }
  | { readonly k: 'ts'; readonly v: number }
  | { readonly k: 'dur'; readonly v: bigint }
  | { readonly k: 'geo'; readonly v: readonly number[] }
  | { readonly k: 'list'; readonly v: readonly Value[] }
  /** An object, kept as its canonical JSON (equality compares it). */
  | { readonly k: 'obj'; readonly v: string };

export const NULL: Value = { k: 'null' };
export const TRUE: Value = { k: 'bool', v: true };
export const FALSE: Value = { k: 'bool', v: false };
export const bool = (v: boolean): Value => (v ? TRUE : FALSE);

/** Canonical JSON of an object: keys sorted by ordinal, no white space. */
function canonicalJson(value: unknown): string {
  if (Array.isArray(value)) {
    return `[${value.map(canonicalJson).join(',')}]`;
  }
  if (typeof value === 'object' && value !== null) {
    const entries = Object.entries(value).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0));
    return `{${entries.map(([k, v]) => `${JSON.stringify(k)}:${canonicalJson(v)}`).join(',')}}`;
  }
  return JSON.stringify(value) ?? 'null';
}

/** A wire `WpValue` whose integer may already be a bigint (to keep 64-bit integers exact). */
export type WireValue =
  WpValue | { readonly k: 'int'; readonly v: bigint } | { readonly k: 'list'; readonly v: readonly WireValue[] };

/** Converts the JSON form of a value; throws on a malformed decimal, instant or duration. */
export function fromWire(value: WireValue): Value {
  switch (value.k) {
    case 'null':
      return NULL;
    case 'bool':
      return bool(value.v);
    case 'int':
      return { k: 'int', v: BigInt(value.v) };
    case 'dec': {
      const negative = value.v.startsWith('-');
      const parsed = Decimal.tryParse(negative ? value.v.slice(1) : value.v);
      if (parsed === undefined) {
        throw new Error(`invalid decimal ${value.v}`);
      }
      return { k: 'dec', v: negative ? parsed.neg() : parsed };
    }
    case 'enum':
    case 'str':
      return { k: value.k, v: value.v };
    case 'ts': {
      const ms = parseIsoTimestamp(value.v);
      if (ms === undefined) {
        throw new Error(`invalid instant ${value.v}`);
      }
      return { k: 'ts', v: ms };
    }
    case 'dur': {
      const ticks = parseWireDuration(value.v);
      if (ticks === undefined) {
        throw new Error(`invalid duration ${value.v}`);
      }
      return { k: 'dur', v: ticks };
    }
    case 'geo':
      return { k: 'geo', v: value.v };
    case 'list':
      return { k: 'list', v: value.v.map(fromWire) };
    case 'obj':
      return { k: 'obj', v: canonicalJson(value.v) };
  }
}

/** The JSON form of a value; integers beyond ±2^53 become imprecise numbers (use {@link valueToJson} for exact text). */
export function toWire(value: Value): WpValue {
  switch (value.k) {
    case 'null':
      return { k: 'null' };
    case 'bool':
      return { k: 'bool', v: value.v };
    case 'int':
      return { k: 'int', v: Number(value.v) };
    case 'dec':
      return { k: 'dec', v: value.v.toString() };
    case 'enum':
    case 'str':
      return { k: value.k, v: value.v };
    case 'ts':
      return { k: 'ts', v: formatTimestamp(value.v) };
    case 'dur':
      return { k: 'dur', v: formatDuration(value.v) };
    case 'geo':
      return { k: 'geo', v: value.v };
    case 'list':
      return { k: 'list', v: value.v.map(toWire) };
    case 'obj':
      return { k: 'obj', v: JSON.parse(value.v) as Record<string, unknown> };
  }
}

/** Replaces lone surrogates by U+FFFD, as System.Text.Json does when it writes a string. */
function wellFormed(text: string): string {
  return text.replace(/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/g, '\ufffd');
}

/** Exact JSON text of a value (`{"k":"int","v":9223372036854775807}`), as the C# `WpValueJsonConverter` writes it. */
export function valueToJson(value: Value): string {
  switch (value.k) {
    case 'int':
      return `{"k":"int","v":${value.v.toString()}}`;
    case 'list':
      return `{"k":"list","v":[${value.v.map(valueToJson).join(',')}]}`;
    case 'obj':
      return `{"k":"obj","v":${value.v}}`;
    case 'str':
    case 'enum':
      return JSON.stringify({ k: value.k, v: wellFormed(value.v) });
    default:
      return JSON.stringify(toWire(value));
  }
}

/** `WpValue.Equals`: same kind and same value (lists element by element). */
export function strictEquals(a: Value, b: Value): boolean {
  if (a.k !== b.k) {
    return false;
  }
  switch (a.k) {
    case 'null':
      return true;
    case 'dec':
      return a.v.equals((b as typeof a).v);
    case 'geo': {
      const other = (b as typeof a).v;
      return a.v.length === other.length && a.v.every((n, i) => n === other[i]);
    }
    case 'list': {
      const other = (b as typeof a).v;
      return a.v.length === other.length && a.v.every((item, i) => strictEquals(item, other[i] ?? NULL));
    }
    default:
      return a.v === (b as typeof a).v;
  }
}
