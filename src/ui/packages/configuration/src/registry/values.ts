import type { Coordinates, CustomFieldRecord, DeviceGeometry, RegistryValue } from './registryApi.ts';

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
export type ValueInput = 'integer' | 'number' | 'boolean' | 'string' | 'duration' | 'timestamp' | 'date';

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
  date: 'str',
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

const customInput: Record<CustomFieldRecord['kind'], AttributeField['input']> = {
  string: 'string',
  int: 'integer',
  decimal: 'number',
  bool: 'string',
  date: 'date',
  enum: 'string',
};

/** The longest text of a custom field (REG §4). */
export const maxCustomText = 1000;

/**
 * Reads the text of a custom field's input (UIF-U-054): empty means no value, also of a required field (the caller says so,
 * the value may be cleared on the way to another one). Yes and no are a choice, because "no value" is a third answer.
 */
export function parseCustomField(field: CustomFieldRecord, raw: string): Parsed {
  if (field.kind === 'bool') {
    return { ok: true, value: raw === '' ? undefined : { k: 'bool', v: raw === 'true' } };
  }
  if (raw.trim().length > maxCustomText) {
    return { ok: false, key: 'config.validation.maxLength', args: { limit: maxCustomText } };
  }
  const input = customInput[field.kind];
  return parseValue({ input, kind: kindOfInput[input], required: false }, raw);
}

/** The members of a device's geometry with their bounds (REG §4), in the order they are shown. */
export const geometryMembers = ['latitude', 'longitude', 'azimuth', 'fieldOfView', 'range'] as const;
/** Those that say where a site or location is. */
export const coordinateMembers = ['latitude', 'longitude'] as const;
export type GeometryMember = (typeof geometryMembers)[number];
interface Bounds {
  minimum: number;
  maximum: number;
  /** The bound itself is not allowed. */
  open?: 'minimum' | 'maximum';
}
const bounds: Record<GeometryMember, Bounds> = {
  latitude: { minimum: -90, maximum: 90 },
  longitude: { minimum: -180, maximum: 180 },
  azimuth: { minimum: 0, maximum: 360, open: 'maximum' },
  fieldOfView: { minimum: 0, maximum: 360, open: 'minimum' },
  range: { minimum: 0, maximum: 10_000, open: 'minimum' },
};

/** The problem of the text of a geometry member, or `undefined`. */
export function geometryProblem(
  member: GeometryMember,
  text: string,
): { key: string; args: Record<string, unknown> } | undefined {
  const { open, ...limits } = bounds[member];
  const parsed = parseValue({ input: 'number', kind: 'dec', required: false, ...limits }, text);
  if (!parsed.ok) {
    return { key: parsed.key, args: parsed.args };
  }
  return parsed.value !== undefined && open !== undefined && Number(text) === limits[open]
    ? { key: open === 'minimum' ? 'config.validation.above' : 'config.validation.below', args: { limit: limits[open] } }
    : undefined;
}

/** Problems of a geometry as typed (UIF-U-055): numbers in their bounds, latitude and longitude both or neither. */
export function geometryProblems(
  texts: Readonly<Partial<Record<GeometryMember, string>>>,
): Partial<Record<GeometryMember, { key: string; args: Record<string, unknown> }>> {
  const problems: Partial<Record<GeometryMember, { key: string; args: Record<string, unknown> }>> = {};
  for (const member of geometryMembers) {
    const problem = geometryProblem(member, texts[member] ?? '');
    if (problem !== undefined) {
      problems[member] = problem;
    }
  }
  const latitude = (texts.latitude ?? '').trim();
  const longitude = (texts.longitude ?? '').trim();
  if ((latitude === '') !== (longitude === '')) {
    problems[latitude === '' ? 'latitude' : 'longitude'] = { key: 'config.validation.required', args: {} };
  }
  return problems;
}

/** The text of every member of a geometry. */
export const geometryTexts = (
  geometry: DeviceGeometry | Coordinates | null | undefined,
): Record<GeometryMember, string> =>
  Object.fromEntries(
    geometryMembers.map((member) => [member, String((geometry as DeviceGeometry | undefined)?.[member] ?? '')]),
  ) as Record<GeometryMember, string>;
