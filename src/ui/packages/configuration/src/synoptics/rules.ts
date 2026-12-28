import type { PropertyInfo } from '@watchpoint/expressions';
import { isRecord, records, str } from '@watchpoint/operation/synoptics';
import type { PlanElement } from './document.ts';
import { numberFrom } from './numbers.ts';

/** The states of the plan format, the worst last. */
export const states = [
  'normal',
  'normalActive',
  'disabled',
  'maintenance',
  'unknown',
  'warning',
  'offline',
  'fault',
  'alarm',
] as const;

export type ConditionKind = 'state' | 'property' | 'expression';
export type Operator = 'in' | 'equals' | 'gt' | 'lt';

/** A condition while it is written: everything as text, whatever kind is shown now. */
export interface ConditionDraft {
  readonly kind: ConditionKind;
  readonly states: readonly string[];
  readonly property: string;
  readonly operator: Operator;
  readonly values: readonly string[];
  readonly expression: string;
}

/** What a rule does. An icon is offered for a device only, whose symbol it replaces; one that is written elsewhere stays. */
export const effects = ['fill', 'stroke', 'icon', 'blink', 'badge', 'visibility'] as const;
export type Effect = (typeof effects)[number];

export interface RuleDraft {
  readonly condition: ConditionDraft;
  readonly does: Readonly<Partial<Record<Effect, unknown>>>;
  /** What the dialog does not show. */
  readonly kept: Readonly<Record<string, unknown>>;
}

type Properties = ReadonlyMap<string, PropertyInfo>;
type Written = Readonly<Record<string, unknown>>;

const isNumber = (info: PropertyInfo | undefined) => info?.valueType === 'integer' || info?.valueType === 'decimal';

/** The comparisons that make sense for a property. */
export function operatorsOf(info: PropertyInfo | undefined): readonly Operator[] {
  if (info === undefined) {
    return ['equals', 'gt', 'lt', 'in'];
  }
  return info.valueType === 'enum' ? ['in'] : isNumber(info) ? ['gt', 'lt', 'equals'] : ['equals'];
}

export const hasRules = (e: PlanElement) => ['device', 'zone', 'value', 'gauge', 'bar', 'sparkline'].includes(e.type);

/** What the condition of an element can ask: what has neither a device nor a state never changes. */
export const conditionKinds = (e: PlanElement): readonly ConditionKind[] =>
  str(e.device) !== undefined ? ['state', 'property', 'expression'] : e.type === 'zone' ? ['state'] : [];

const operators = ['in', 'equals', 'gt', 'lt'] as const;

/** A rule as it is written, taken apart for its dialog; a new one asks for the alarm. */
export function draftOf(rule: unknown, properties: Properties): RuleDraft {
  const { when, ...rest } = (isRecord(rule) ? rule : {}) as Written;
  const said = (isRecord(when) ? when : {}) as Written;
  const property = str(said['property']);
  const written = operators.find((one) => said[one] !== undefined) ?? 'equals';
  const value = said[written];
  /** Codes are ticked; what is written by hand has a space after each semicolon. */
  const isCode = property !== undefined && properties.get(property)?.valueType === 'enum';
  const operator = written === 'equals' && isCode ? 'in' : written;
  const does = Object.fromEntries(effects.flatMap((key) => (rest[key] === undefined ? [] : [[key, rest[key]]])));
  return {
    condition: {
      kind: property !== undefined ? 'property' : str(said['expression']) !== undefined ? 'expression' : 'state',
      states: Array.isArray(said['state'])
        ? said['state'].filter((s): s is string => typeof s === 'string')
        : ['alarm'],
      property: property ?? [...properties.keys()][0] ?? '',
      operator,
      values:
        value === undefined
          ? []
          : (Array.isArray(value) ? value : [value]).map((one, i) => `${i === 0 || isCode ? '' : ' '}${String(one)}`),
      expression: str(said['expression']) ?? '',
    },
    does,
    kept: Object.fromEntries(Object.entries(rest).filter(([key]) => !effects.some((effect) => effect === key))),
  };
}

/** The value of a property as its type has it; `undefined` for what it cannot have. */
function typed(
  text: string,
  info: PropertyInfo | undefined,
  operator: Operator,
): string | number | boolean | undefined {
  if (isNumber(info) || operator === 'gt' || operator === 'lt') {
    return numberFrom(text);
  }
  if (info?.valueType === 'boolean') {
    return text === 'true' ? true : text === 'false' ? false : undefined;
  }
  return text.trim() === '' ? undefined : text;
}

/** The condition as the plan has it; `undefined` while something is missing. */
export function conditionOf(draft: ConditionDraft, properties: Properties): Written | undefined {
  switch (draft.kind) {
    case 'state':
      return draft.states.length === 0 ? undefined : { state: draft.states };
    case 'expression':
      return draft.expression.trim() === '' ? undefined : { expression: draft.expression };
    case 'property': {
      const info = properties.get(draft.property);
      const texts =
        draft.operator === 'in' ? draft.values.map((text) => text.trim()).filter((text) => text !== '') : draft.values;
      const values = texts.map((text) => typed(text, info, draft.operator));
      if (draft.property === '' || values.length === 0 || values.includes(undefined)) {
        return undefined;
      }
      return { property: draft.property, [draft.operator]: draft.operator === 'in' ? values : values[0] };
    }
  }
}

/** The rule as the plan has it; `undefined` while it has no condition or does nothing. */
export function ruleOf(draft: RuleDraft, properties: Properties): Written | undefined {
  const when = conditionOf(draft.condition, properties);
  const does = Object.fromEntries(
    Object.entries(draft.does).flatMap(([key, value]): [string, unknown][] => {
      const said = typeof value === 'string' ? value.trim() : value;
      return said === undefined || said === '' || (key === 'blink' && said === false) ? [] : [[key, said]];
    }),
  );
  const rule = { ...does, ...draft.kept };
  return when === undefined || Object.keys(rule).length === 0 ? undefined : { when, ...rule };
}

export const rulesOf = (e: PlanElement): readonly Written[] =>
  records((e as Written)['appearance']) as readonly unknown[] as readonly Written[];

/** The most rules of an element (`schemas/synoptic.schema.json`). */
export const mostRules = 20;
