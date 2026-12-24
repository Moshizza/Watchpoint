import type { ClientProblem } from '../forms/validation.ts';
import { validateClient } from '../forms/validation.ts';
import type { ObjectSchema } from '../shared/objectTypes.ts';
import { valueAt, withValueAt } from '../shared/problems.ts';
import type { SecretField } from './integrationsApi.ts';

type Scalar = string | number;

/** A property of a parameter schema (SCM §4.4), with the hints connectors use for lists (`x-wp-items`, `widget`). */
export interface SettingsProperty {
  /** `string`, `integer`, `number`, `boolean`, `duration`, `timestamp`, `entityRef`, `array`, `object`. */
  type?: string;
  enum?: Scalar[];
  default?: unknown;
  minimum?: number | string;
  maximum?: number | string;
  minLength?: number;
  maxLength?: number;
  minItems?: number;
  maxItems?: number;
  pattern?: string;
  format?: string;
  properties?: Record<string, SettingsProperty>;
  required?: string[];
  items?: SettingsProperty;
  /** What the items of an array are; `items` is limited to scalars (SCM §4.4). */
  'x-wp-items'?: SettingsProperty;
  'x-wp-ui'?: { widget?: string; csv?: boolean; columns?: string[] };
}

/** The settings schema of a connector (SCM §4.4) with its form hints. */
export interface SettingsSchema extends Omit<SettingsProperty, 'x-wp-ui'> {
  properties?: Record<string, SettingsProperty>;
  'x-wp-ui'?: {
    groups?: { id: string; fields: string[] }[];
    advanced?: string[];
    visibleWhen?: Record<string, { field: string; equals: unknown }>;
  };
}

/** How a field is drawn: a plain input, or one of the parts `SettingsForm` adds. */
export type SettingsWidget = 'scalar' | 'enum' | 'duration' | 'table' | 'list' | 'json';

/** One field of the form: a leaf of the schema, named by its path (`defaults/interval`). */
export interface SettingsField {
  key: string;
  property: SettingsProperty;
  /** Required whenever the form is sent (every object above it is required too). */
  required: boolean;
  widget: SettingsWidget;
  group: string;
  advanced: boolean;
  visibleWhen: { field: string; equals: unknown } | undefined;
}

/** Form values by field key. */
export type SettingsValues = Record<string, unknown>;

/** What the items of an array are. */
export const itemsOf = (property: SettingsProperty): SettingsProperty | undefined =>
  property['x-wp-items'] ?? property.items;

const isScalar = (property: SettingsProperty) => property.type !== 'object' && property.type !== 'array';

function widgetOf(property: SettingsProperty): SettingsWidget {
  if (property.type === 'array') {
    const item = itemsOf(property);
    if (item?.type === 'object' && Object.keys(item.properties ?? {}).length > 0) {
      return 'table';
    }
    return item?.type === 'string' ? 'list' : 'json';
  }
  if (property.type === 'object') {
    return 'json';
  }
  if (property.enum !== undefined) {
    return 'enum';
  }
  return property.type === 'duration' ? 'duration' : 'scalar';
}

/** The fields of a settings schema: objects are opened one level (SCM §4.4), hints are looked up by path. */
export function settingsFields(schema: SettingsSchema): SettingsField[] {
  const hints = schema['x-wp-ui'];
  const fields: SettingsField[] = [];
  const add = (key: string, property: SettingsProperty, required: boolean) => {
    const top = key.split('/')[0] ?? key;
    const names = [key, key.replaceAll('/', '.'), top];
    fields.push({
      key,
      property,
      required,
      widget: widgetOf(property),
      group: hints?.groups?.find((group) => group.fields.some((field) => names.includes(field)))?.id ?? '',
      advanced: hints?.advanced?.some((field) => names.includes(field)) ?? false,
      visibleWhen: names.map((name) => hints?.visibleWhen?.[name]).find((condition) => condition !== undefined),
    });
  };
  for (const [name, property] of Object.entries(schema.properties ?? {})) {
    const required = schema.required?.includes(name) ?? false;
    const inner = Object.entries(property.properties ?? {});
    if (property.type === 'object' && inner.length > 0) {
      for (const [child, childProperty] of inner) {
        add(`${name}/${child}`, childProperty, required && (property.required?.includes(child) ?? false));
      }
    } else {
      add(name, property, required);
    }
  }
  return fields;
}

const pointerOf = (key: string) =>
  `/${key
    .split('/')
    .map((segment) => segment.replaceAll('~', '~0'))
    .join('/')}`;

/** The form's values for stored settings: the stored value, else the default. */
export function initialValues(
  fields: readonly SettingsField[],
  settings: Record<string, unknown> = {},
): SettingsValues {
  const values: SettingsValues = {};
  for (const field of fields) {
    const value = valueAt(settings, pointerOf(field.key)) ?? field.property.default;
    if (value !== undefined) {
      values[field.key] = value;
    }
  }
  return values;
}

const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);

/** True when the field is shown for these values (`visibleWhen`). */
export const isShown = (field: SettingsField, values: SettingsValues) =>
  field.visibleWhen === undefined ||
  same(values[field.visibleWhen.field.replaceAll('.', '/')], field.visibleWhen.equals);

/**
 * The settings document of the form's values over the stored one. A default the user did not touch is not written, so
 * that a later version of the package can change it; what was stored stays stored, except what a nested object no longer
 * declares: the API refuses it (SCM §4.4) and the form has no field to remove it.
 */
export function settingsDocument(
  fields: readonly SettingsField[],
  values: SettingsValues,
  stored: Record<string, unknown> = {},
): Record<string, unknown> {
  let document: unknown = withoutUndeclared(fields, stored);
  for (const field of fields) {
    const pointer = pointerOf(field.key);
    const value = values[field.key];
    const known = valueAt(stored, pointer) !== undefined;
    if (value === undefined || value === '' || !isShown(field, values)) {
      if (known) {
        document = withValueAt(document, pointer, undefined);
      }
    } else if (known || field.required || !same(value, field.property.default)) {
      document = withValueAt(document, pointer, typedValue(field.property, value));
    }
  }
  return document as Record<string, unknown>;
}

/** The stored document without the members of an opened object that have no field. */
function withoutUndeclared(fields: readonly SettingsField[], stored: Record<string, unknown>): unknown {
  const declared = new Set(fields.map((field) => field.key));
  const objects = new Set(
    fields.filter((field) => field.key.includes('/')).map((field) => field.key.replace(/\/.*/, '')),
  );
  let document: unknown = stored;
  for (const name of objects) {
    const object = valueAt(stored, pointerOf(name));
    for (const member of Object.keys(typeof object === 'object' && object !== null ? object : {})) {
      if (!declared.has(`${name}/${member}`)) {
        document = withValueAt(document, pointerOf(`${name}/${member}`), undefined);
      }
    }
  }
  return document;
}

/** An enumeration of numbers comes out of a `select` as text. */
function typedValue(property: SettingsProperty, value: unknown): unknown {
  return (property.type === 'integer' || property.type === 'number') && typeof value === 'string'
    ? Number(value)
    : value;
}

const durationPattern = '^P(?!$)(\\d+D)?(T(?=\\d)(\\d+H)?(\\d+M)?(\\d+(\\.\\d+)?S)?)?$';

/** The property as plain JSON Schema for Ajv: the dialect's own types become strings. */
function plainProperty(property: SettingsProperty): Record<string, unknown> {
  const { type, ...rest } = property;
  const plain: Record<string, unknown> = { ...rest };
  for (const keyword of ['default', 'x-wp-items', 'x-wp-ui', 'items', 'properties']) {
    Reflect.deleteProperty(plain, keyword);
  }
  if (type === 'duration' || type === 'timestamp' || type === 'entityRef') {
    // Bounds of a duration are durations: checked apart (`durationProblems`).
    Reflect.deleteProperty(plain, 'minimum');
    Reflect.deleteProperty(plain, 'maximum');
    plain['type'] = 'string';
    if (type === 'duration') {
      plain['pattern'] = durationPattern;
    }
    return plain;
  }
  if (type !== undefined) {
    plain['type'] = type;
  }
  const items = itemsOf(property);
  if (items !== undefined) {
    plain['items'] = plainProperty(items);
  }
  if (property.properties !== undefined) {
    plain['properties'] = Object.fromEntries(
      Object.entries(property.properties).map(([name, child]) => [name, plainProperty(child)]),
    );
  }
  return plain;
}

/** The settings schema as plain JSON Schema (one object per schema: Ajv compiles it once). */
export function plainSchema(schema: SettingsSchema): ObjectSchema {
  return plainProperty(schema as SettingsProperty) as unknown as ObjectSchema;
}

/** Seconds of an ISO 8601 duration of days, hours, minutes and (decimal) seconds; undefined when it is not one. */
export function durationSeconds(iso: string): number | undefined {
  if (!new RegExp(durationPattern).test(iso)) {
    return undefined;
  }
  const part = (unit: string, scale: number) => Number(new RegExp(`([\\d.]+)${unit}`).exec(iso)?.[1] ?? 0) * scale;
  const time = iso.split('T')[1] ?? '';
  const inTime = (unit: string, scale: number) => Number(new RegExp(`([\\d.]+)${unit}`).exec(time)?.[1] ?? 0) * scale;
  return (iso.includes('D') ? part('D', 86_400) : 0) + inTime('H', 3600) + inTime('M', 60) + inTime('S', 1);
}

/** Bounds of the durations: Ajv knows no such type. */
function durationProblems(property: SettingsProperty, value: unknown, path: string): ClientProblem[] {
  if (property.type === 'duration') {
    const seconds = typeof value === 'string' ? durationSeconds(value) : undefined;
    const bound = (limit: unknown) => (typeof limit === 'string' ? durationSeconds(limit) : undefined);
    const minimum = bound(property.minimum);
    const maximum = bound(property.maximum);
    if (seconds !== undefined && minimum !== undefined && seconds < minimum) {
      return [{ path, key: 'config.integrations.settings.minimumDuration', args: { seconds: minimum } }];
    }
    if (seconds !== undefined && maximum !== undefined && seconds > maximum) {
      return [{ path, key: 'config.integrations.settings.maximumDuration', args: { seconds: maximum } }];
    }
    return [];
  }
  if (Array.isArray(value)) {
    const items = itemsOf(property);
    return items === undefined ? [] : value.flatMap((item, index) => durationProblems(items, item, `${path}/${index}`));
  }
  if (typeof value === 'object' && value !== null) {
    return Object.entries(property.properties ?? {}).flatMap(([name, child]) =>
      durationProblems(child, (value as Record<string, unknown>)[name], `${path}/${name}`),
    );
  }
  return [];
}

/** Client-side problems of a settings document, by JSON pointer into it; the server stays the authority. */
export function settingsProblems(
  schema: SettingsSchema,
  plain: ObjectSchema,
  document: Record<string, unknown>,
): ClientProblem[] {
  return [...validateClient(plain, document), ...durationProblems(schema as SettingsProperty, document, '')];
}

/** The scalar columns of a table of objects: the ones the schema asks for, else the first eight. */
export function tableColumns(property: SettingsProperty): string[] {
  const items = itemsOf(property)?.properties ?? {};
  const scalars = Object.keys(items).filter((name) => isScalar(items[name] ?? {}));
  const wanted = property['x-wp-ui']?.columns?.filter((name) => scalars.includes(name));
  return wanted ?? scalars.slice(0, 8);
}

/** A cell of a CSV file or of a table as the value of its property; `''` is no value. */
export function cellValue(property: SettingsProperty | undefined, text: string): unknown {
  const trimmed = text.trim();
  if (trimmed === '') {
    return undefined;
  }
  switch (property?.type) {
    case 'integer':
    case 'number': {
      const number = Number(trimmed);
      return Number.isNaN(number) ? trimmed : number;
    }
    case 'boolean':
      return /^(true|1|yes)$/i.test(trimmed);
    case 'array':
      return trimmed
        .split(/[|;]/)
        .map((item) => item.trim())
        .filter((item) => item !== '');
    default:
      return trimmed;
  }
}

/** Rows of a CSV file whose first line names the properties (IRT connectors with `x-wp-ui.csv`); others are ignored. */
export function rowsOfCsv(property: SettingsProperty, csv: readonly string[][]): Record<string, unknown>[] {
  const items = itemsOf(property)?.properties ?? {};
  const header = (csv[0] ?? []).map((name) => name.trim());
  return csv
    .slice(1)
    .filter((line) => line.some((cell) => cell.trim() !== ''))
    .map((line) => {
      const row: Record<string, unknown> = {};
      header.forEach((name, index) => {
        const item = items[name];
        const value = item?.type === 'object' ? undefined : cellValue(item, line[index] ?? '');
        if (item !== undefined && value !== undefined) {
          row[name] = value;
        }
      });
      return row;
    });
}

/** Whether `id` is a secret of the field: its id, or `<id>:<name>` for a family (SCM §5.3). */
export function secretMatches(field: SecretField, id: string): boolean {
  return field.pattern === true
    ? id.startsWith(`${field.id}:`) && /^[A-Za-z0-9._-]{1,64}$/.test(id.slice(field.id.length + 1))
    : id === field.id;
}

/** The required secrets that are neither typed nor stored. */
export const missingSecrets = (
  fields: readonly SecretField[],
  typed: Readonly<Record<string, string>>,
  stored: Readonly<Record<string, unknown>> = {},
) =>
  fields.filter(
    (field) =>
      field.required &&
      !Object.entries(typed).some(([id, value]) => value !== '' && secretMatches(field, id)) &&
      !Object.keys(stored).some((id) => secretMatches(field, id)),
  );

/** The typed secrets as sent: the empty ones are left out. */
export const secretsToSend = (typed: Readonly<Record<string, string>>): Record<string, string> =>
  Object.fromEntries(Object.entries(typed).filter(([, value]) => value !== ''));
