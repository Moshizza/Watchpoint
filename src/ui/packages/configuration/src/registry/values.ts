import type { RegistryValue } from './registryApi.ts';

/** A value in its full JSON form (`WpValue`, MDL §3): `{ "k": kind, "v": value }`. */
export interface WpValueJson {
  k: string;
  v?: unknown;
}

export const isWpValue = (value: unknown): value is WpValueJson =>
  typeof value === 'object' &&
  value !== null &&
  !Array.isArray(value) &&
  typeof (value as { k?: unknown }).k === 'string';

/** The inputs a typed value is edited with; other kinds (lists, objects, geo, references) stay read-only. */
export type ValueInput = 'integer' | 'number' | 'boolean' | 'string' | 'duration' | 'timestamp';

const inputOfKind: Record<string, ValueInput> = {
  int: 'integer',
  dec: 'number',
  bool: 'boolean',
  str: 'string',
  enum: 'string',
  dur: 'duration',
  ts: 'timestamp',
};
const kindOfInput: Record<ValueInput, string> = {
  integer: 'int',
  number: 'dec',
  boolean: 'bool',
  string: 'str',
  duration: 'dur',
  timestamp: 'ts',
};
const inputOfSchemaType: Record<string, ValueInput> = {
  integer: 'integer',
  number: 'number',
  boolean: 'boolean',
  string: 'string',
  duration: 'duration',
  timestamp: 'timestamp',
};

/** The input of a value from its kind, or `undefined` when it is not editable here. */
export const inputOf = (value: RegistryValue | undefined): ValueInput | undefined =>
  isWpValue(value) ? inputOfKind[value.k] : undefined;

/** One editable attribute: from the device type's attribute schema (MDL `ParameterSchema`) or an existing value. */
export interface AttributeField {
  key: string;
  input: ValueInput;
  /** The value kind written (an existing value keeps its kind, e.g. `enum`). */
  kind: string;
  required: boolean;
  options?: string[];
  minimum?: number;
  maximum?: number;
}

interface SchemaProperty {
  type?: string;
  enum?: unknown[];
  minimum?: number;
  maximum?: number;
}

/**
 * The attribute fields of a device (UIF-U-053): one per property of the type's attribute schema with a simple type,
 * else (type schema unavailable) one per existing value of a simple kind.
 */
export function attributeFields(schema: unknown, values: Record<string, RegistryValue>): AttributeField[] {
  const typed = schema as { properties?: Record<string, SchemaProperty>; required?: string[] } | undefined;
  if (typed?.properties !== undefined) {
    return Object.entries(typed.properties).flatMap(([key, property]) => {
      const input = inputOfSchemaType[property.type ?? ''];
      if (input === undefined) {
        return [];
      }
      const existing = values[key];
      const field: AttributeField = {
        key,
        input,
        kind: isWpValue(existing) && inputOfKind[existing.k] === input ? existing.k : kindOfInput[input],
        required: typed.required?.includes(key) === true,
      };
      if (property.enum !== undefined) {
        field.options = property.enum.map(String);
      }
      if (property.minimum !== undefined) {
        field.minimum = property.minimum;
      }
      if (property.maximum !== undefined) {
        field.maximum = property.maximum;
      }
      return [field];
    });
  }
  return Object.entries(values).flatMap(([key, value]) => {
    const input = inputOf(value);
    return input === undefined || !isWpValue(value) ? [] : [{ key, input, kind: value.k, required: false }];
  });
}

/** The text an input shows for a value. */
export const inputText = (value: RegistryValue | undefined): string => {
  if (!isWpValue(value) || value.v === undefined || value.v === null) {
    return '';
  }
  return typeof value.v === 'object' ? JSON.stringify(value.v) : String(value.v as string | number | boolean);
};

/** What an edited input gives: the value (`undefined` = no value), or the problem with its message key and args. */
export type Parsed =
  { ok: true; value: WpValueJson | undefined } | { ok: false; key: string; args: Record<string, unknown> };

const integer = /^-?\d+$/;
const decimal = /^-?\d+(\.\d+)?$/;

/** Parses the text (or checkbox state) of a typed input into its value, checking type, range and choices. */
export function parseValue(
  field: Pick<AttributeField, 'input' | 'kind' | 'required' | 'options' | 'minimum' | 'maximum'>,
  raw: string | boolean,
): Parsed {
  if (typeof raw === 'boolean') {
    return { ok: true, value: { k: field.kind, v: raw } };
  }
  const text = raw.trim();
  if (text === '') {
    return field.required ? { ok: false, key: 'config.validation.required', args: {} } : { ok: true, value: undefined };
  }
  if (field.input === 'integer' || field.input === 'number') {
    if (!(field.input === 'integer' ? integer : decimal).test(text)) {
      return { ok: false, key: 'config.validation.type', args: { type: field.input } };
    }
    const number = Number(text);
    if (field.minimum !== undefined && number < field.minimum) {
      return { ok: false, key: 'config.validation.minimum', args: { limit: field.minimum } };
    }
    if (field.maximum !== undefined && number > field.maximum) {
      return { ok: false, key: 'config.validation.maximum', args: { limit: field.maximum } };
    }
    return { ok: true, value: { k: field.kind, v: field.input === 'integer' ? number : text } };
  }
  if (field.options !== undefined && !field.options.includes(text)) {
    return { ok: false, key: 'config.validation.enum', args: {} };
  }
  return { ok: true, value: { k: field.kind, v: text } };
}

/** The point of a device's geometry (GeoJSON `[longitude, latitude]`), as the editor shows it. */
export interface GeoPoint {
  latitude: string;
  longitude: string;
}

export const pointOf = (geometry: { type: string; coordinates: number[] } | null): GeoPoint => ({
  longitude: geometry?.coordinates[0] === undefined ? '' : String(geometry.coordinates[0]),
  latitude: geometry?.coordinates[1] === undefined ? '' : String(geometry.coordinates[1]),
});

const latitude: AttributeField = {
  key: 'latitude',
  input: 'number',
  kind: 'dec',
  required: false,
  minimum: -90,
  maximum: 90,
};
const longitude: AttributeField = {
  key: 'longitude',
  input: 'number',
  kind: 'dec',
  required: false,
  minimum: -180,
  maximum: 180,
};

/** Problems of a point (UIF-U-055): numbers, latitude in [-90, 90], longitude in [-180, 180], both or neither. */
export function geometryProblems(
  point: GeoPoint,
): Partial<Record<keyof GeoPoint, { key: string; args: Record<string, unknown> }>> {
  const problems: Partial<Record<keyof GeoPoint, { key: string; args: Record<string, unknown> }>> = {};
  for (const [name, field] of [
    ['latitude', latitude],
    ['longitude', longitude],
  ] as const) {
    const parsed = parseValue({ ...field, required: point.latitude !== '' || point.longitude !== '' }, point[name]);
    if (!parsed.ok) {
      problems[name] = { key: parsed.key, args: parsed.args };
    }
  }
  return problems;
}
