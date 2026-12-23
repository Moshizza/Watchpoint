import {
  jsonString,
  parse,
  tokenize,
  type AstNode,
  type DeviceTypeInfo,
  type PropertyInfo,
} from '@watchpoint/expressions';

/** Comparison operators the form-based builder offers (UIF §9 TriggerEditor). */
export const builderOperators = ['==', '!=', '<', '<=', '>', '>='] as const;
export type BuilderOperator = (typeof builderOperators)[number];

/** One `device.<capability>.<property> <operator> <value>` comparison; `value` is the text the user typed or chose. */
export interface ConditionRow {
  property: string;
  operator: BuilderOperator;
  value: string;
}

/** What the builder edits: comparisons joined by one operator. */
export interface BuiltCondition {
  join: '&&' | '||';
  rows: ConditionRow[];
}

/** The properties of the types in scope by `capability.property`, first definition wins. */
export function propertiesOf(types: readonly DeviceTypeInfo[]): Map<string, PropertyInfo> {
  const properties = new Map<string, PropertyInfo>();
  for (const type of types) {
    for (const [path, property] of Object.entries(type.properties)) {
      if (!properties.has(path)) {
        properties.set(path, property);
      }
    }
  }
  return properties;
}

const numeric = new Set(['integer', 'decimal']);

/** The CEL literal of a row's value for the property's type: text and enum codes quoted, numbers and booleans as typed. */
export function literalOf(property: PropertyInfo | undefined, value: string): string {
  const type = property?.valueType;
  if (type === 'boolean') {
    return value === 'true' ? 'true' : 'false';
  }
  if (type !== undefined && numeric.has(type)) {
    const trimmed = value.trim();
    return /^-?\d+(\.\d+)?$/.test(trimmed) ? trimmed : jsonString(trimmed);
  }
  return jsonString(value);
}

/** The CEL expression of a built condition (UIF-U-075): `device.doorPosition.position == "open" && …`. */
export function generateCondition(condition: BuiltCondition, properties: ReadonlyMap<string, PropertyInfo>): string {
  return condition.rows
    .map((row) => `device.${row.property} ${row.operator} ${literalOf(properties.get(row.property), row.value)}`)
    .join(` ${condition.join} `);
}

function propertyPath(node: AstNode): string | undefined {
  if (node.type !== 'MemberAccess' || node.target.type !== 'MemberAccess') {
    return undefined;
  }
  const capability = node.target;
  return capability.target.type === 'Identifier' && capability.target.name === 'device'
    ? `${capability.member}.${node.member}`
    : undefined;
}

function literalText(node: AstNode): string | undefined {
  if (node.type !== 'Literal') {
    return undefined;
  }
  switch (node.kind) {
    case 'string':
      return node.value;
    case 'bool':
      return node.value ? 'true' : 'false';
    case 'int':
      return node.value.toString();
    case 'decimal':
      return node.value.toString();
    default:
      return undefined;
  }
}

function leaves(node: AstNode, join: string, out: AstNode[]): boolean {
  if (node.type === 'Binary' && node.op === join) {
    return leaves(node.left, join, out) && leaves(node.right, join, out);
  }
  out.push(node);
  return true;
}

/**
 * The builder's view of an expression when it has one (UIF-U-076): comparisons of `device.<cap>.<prop>` with a literal,
 * all joined by `&&` or all by `||`. Anything else (functions, mixed joins, `!`, parentheses that change grouping…) is
 * only editable as raw CEL.
 */
export function parseCondition(source: string): BuiltCondition | undefined {
  const lexed = tokenize(source);
  if (lexed.diagnostics.length > 0) {
    return undefined;
  }
  const parsed = parse(lexed.tokens);
  if (parsed.ast === undefined || parsed.diagnostics.length > 0) {
    return undefined;
  }
  const root = parsed.ast;
  const join = root.type === 'Binary' && root.op === '||' ? '||' : '&&';
  const nodes: AstNode[] = [];
  leaves(root, join, nodes);
  const rows: ConditionRow[] = [];
  for (const node of nodes) {
    if (node.type !== 'Binary' || !(builderOperators as readonly string[]).includes(node.op)) {
      return undefined;
    }
    const property = propertyPath(node.left);
    const value = literalText(node.right);
    if (property === undefined || value === undefined) {
      return undefined;
    }
    rows.push({ property, operator: node.op as BuilderOperator, value });
  }
  return { join, rows };
}
