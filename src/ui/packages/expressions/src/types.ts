/** Static types of expressions (spec EXP §4.3); the kind names are the C# `ExprTypeKind` names in lower case. */
export type ExprTypeKind =
  'unknown' | 'null' | 'bool' | 'int' | 'decimal' | 'string' | 'timestamp' | 'duration' | 'list' | 'object';

export interface ExprType {
  readonly kind: ExprTypeKind;
  /** Item type of a list. */
  readonly itemType?: ExprType;
  /** Allowed codes of an enum (a string with a closed set of values). */
  readonly enumValues?: readonly string[];
}

export const ExprTypes = {
  unknown: { kind: 'unknown' },
  null: { kind: 'null' },
  bool: { kind: 'bool' },
  int: { kind: 'int' },
  decimal: { kind: 'decimal' },
  string: { kind: 'string' },
  timestamp: { kind: 'timestamp' },
  duration: { kind: 'duration' },
  object: { kind: 'object' },
  listOf: (itemType: ExprType): ExprType => ({ kind: 'list', itemType }),
  enumString: (allowed: readonly string[]): ExprType => ({ kind: 'string', enumValues: allowed }),
} as const satisfies Record<string, ExprType | ((...args: never[]) => ExprType)>;

export function isEnum(type: ExprType): boolean {
  return type.kind === 'string' && type.enumValues !== undefined && type.enumValues.length > 0;
}

export function isNumericWith(a: ExprType, b: ExprType): boolean {
  return (a.kind === 'int' || a.kind === 'decimal') && (b.kind === 'int' || b.kind === 'decimal');
}

/** A capability property as the checker and the editor services need it (spec SCM §4). */
export interface PropertyInfo {
  /** `boolean`, `integer`, `decimal`, `string`, `enum`, `timestamp`, `duration`, `list`, … */
  readonly valueType: string;
  readonly enumValues?: readonly string[];
  readonly itemType?: string | null;
  readonly unit?: string | null;
}

/** A device type as the checker needs it: the C# `DeviceTypeDefinition` subset. */
export interface DeviceTypeInfo {
  /** Type id, e.g. `ac.door`. */
  readonly id: string;
  /** Capability ids, in definition order. */
  readonly capabilities: readonly string[];
  /** Properties by `capability.member`, in definition order. */
  readonly properties: Readonly<Record<string, PropertyInfo>>;
  /** The attributes the type declares, by key (`attributesOf` reads them from its schema). */
  readonly attributes: Readonly<Record<string, PropertyInfo>>;
  /** Type ids of the type and its ancestors (`device.isA`). */
  readonly lineage?: readonly string[];
}

/** A host-provided function (C# `ExprFunction`). */
export interface ExprFunction {
  readonly argumentCount: number;
  readonly result: ExprType;
}

/** What an expression can reference (C# `ExpressionEnvironment`). */
export interface ExpressionEnvironment {
  readonly deviceTypes: readonly DeviceTypeInfo[];
  readonly refs?: Readonly<Record<string, readonly DeviceTypeInfo[]>>;
  readonly variables?: Readonly<Record<string, ExprType>>;
  /** Known calendar keys; when empty every key is accepted. */
  readonly knownCalendars?: readonly string[];
  readonly functions?: Readonly<Record<string, ExprFunction>>;
  /** Checks neither the keys nor the types of attributes, nor what `has`, `quality` and `changedAgo` name: only for something stored that does not compile otherwise (EXP §4.5). */
  readonly attributesUnchecked?: boolean;
  /** Members of `device` (or `device` itself, where there is none), `event` and `inSchedule`, that the place where the expression runs does not know: using one is an error. */
  readonly unavailable?: readonly string[];
}
