import { ExprTypes, type ExprType, type PropertyInfo, isEnum, isNumericWith } from './types.ts';

const record = (value: unknown): Record<string, unknown> | undefined =>
  typeof value === 'object' && value !== null && !Array.isArray(value) ? (value as Record<string, unknown>) : undefined;

/** The value type of a schema field that is not an enum, in the words of `PropertyInfo`. */
const valueTypes: Record<string, string> = {
  boolean: 'boolean',
  integer: 'integer',
  number: 'decimal',
  string: 'string',
  entityRef: 'string',
  timestamp: 'timestamp',
  duration: 'duration',
  array: 'list',
  object: 'object',
};

const valueTypeOf = (field: unknown): string => {
  const type = record(field)?.['type'];
  return typeof type === 'string' && Object.hasOwn(valueTypes, type) ? (valueTypes[type] ?? 'unknown') : 'unknown';
};

function infoOf(field: unknown): PropertyInfo {
  const valueType = valueTypeOf(field);
  const codes = record(field)?.['enum'];
  if (record(field)?.['type'] === 'string' && Array.isArray(codes)) {
    return { valueType: 'enum', enumValues: codes.filter((code): code is string => typeof code === 'string') };
  }
  return valueType === 'list' ? { valueType, itemType: valueTypeOf(record(field)?.['items']) } : { valueType };
}

/** The attributes of a device type from its parameter schema (SCM §4.4), as C# `AttributeTypes` reads them. */
export function attributesOf(schema: unknown): Record<string, PropertyInfo> {
  return Object.fromEntries(
    Object.entries(record(record(schema)?.['properties']) ?? {}).map(([key, field]) => [key, infoOf(field)]),
  );
}

function mapType(valueType: string): ExprType {
  switch (valueType) {
    case 'boolean':
      return ExprTypes.bool;
    case 'integer':
      return ExprTypes.int;
    case 'decimal':
      return ExprTypes.decimal;
    case 'string':
      return ExprTypes.string;
    case 'timestamp':
      return ExprTypes.timestamp;
    case 'duration':
      return ExprTypes.duration;
    case 'object':
      return ExprTypes.object;
    default:
      return ExprTypes.unknown;
  }
}

export function mapAttributeType(info: PropertyInfo): ExprType {
  switch (info.valueType) {
    case 'enum':
      return ExprTypes.enumString(info.enumValues ?? []);
    case 'list':
      return ExprTypes.listOf(mapType(info.itemType ?? 'unknown'));
    default:
      return mapType(info.valueType);
  }
}

/** The type of values that can be of either type; undefined when there is none. */
export function commonType(a: ExprType, b: ExprType): ExprType | undefined {
  if (isNumericWith(a, b)) {
    return a.kind === b.kind ? a : ExprTypes.decimal;
  }
  if (a.kind !== b.kind) {
    return undefined;
  }
  if (a.kind === 'string') {
    return isEnum(a) && isEnum(b)
      ? ExprTypes.enumString([...new Set([...(a.enumValues ?? []), ...(b.enumValues ?? [])])])
      : ExprTypes.string;
  }
  if (a.kind === 'list') {
    const item = commonType(a.itemType ?? ExprTypes.unknown, b.itemType ?? ExprTypes.unknown);
    return item === undefined ? undefined : ExprTypes.listOf(item);
  }
  return a;
}

const MAX_KNOWN = 20;

/** The keys there are, as the diagnostics name them; a long list is cut. */
export const knownKeys = (keys: ReadonlySet<string>): string =>
  keys.size === 0 ? '–' : [...[...keys].sort().slice(0, MAX_KNOWN), ...(keys.size > MAX_KNOWN ? ['…'] : [])].join(', ');

/** A type as the diagnostics name it. */
export const typeWord = (type: ExprType): string =>
  type.kind === 'list' ? `list<${typeWord(type.itemType ?? ExprTypes.unknown)}>` : type.kind;
