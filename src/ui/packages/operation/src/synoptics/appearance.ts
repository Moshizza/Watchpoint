import type { OverallState } from '@watchpoint/model';
import { isRecord, records, str } from './document.ts';

export type Scalar = string | number | boolean;

/** What is known of a device; a property that is not current (bad or stale) is not known. */
export interface Known {
  readonly state: OverallState;
  property(path: string): Scalar | undefined;
}

/** Evaluates a CEL condition over the element's device; `undefined` when it cannot (yet). */
export type Evaluate = (expression: string) => boolean | undefined;

/** What the rules make of an element; `state` paints with the state's colour. */
export interface Look {
  readonly fill: string | undefined;
  readonly stroke: string | undefined;
  readonly icon: string | undefined;
  readonly blink: boolean;
  readonly badge: string | undefined;
  readonly visible: boolean;
  /** A rule could not be evaluated because it is wrong: said in the diagnostics. */
  readonly failed: boolean;
}

export interface Rules {
  readonly appearance: unknown;
  readonly visibleWhen: unknown;
}

/**
 * Whether a condition holds; `undefined` when that cannot be said, because nothing or nothing current is known of the
 * device. An expression that is wrong throws.
 */
export function holds(when: unknown, known: Known | undefined, evaluate: Evaluate): boolean | undefined {
  if (!isRecord(when)) {
    return undefined;
  }
  const condition = when as Readonly<Record<string, unknown>>;
  if (Array.isArray(condition['state'])) {
    return condition['state'].includes(known?.state ?? 'unknown');
  }
  const property = str(condition['property']);
  if (property !== undefined) {
    const value = known?.property(property);
    if (value === undefined) {
      return undefined;
    }
    const { equals, gt, lt } = condition;
    if (Array.isArray(condition['in'])) {
      return condition['in'].includes(value);
    }
    if (equals !== undefined) {
      return value === equals;
    }
    if (typeof value !== 'number') {
      return false;
    }
    return typeof gt === 'number' ? value > gt : typeof lt === 'number' && value < lt;
  }
  const expression = str(condition['expression']);
  return expression === undefined || known === undefined ? undefined : evaluate(expression);
}

/**
 * The look of an element (spec SYN §4.2): for each visual channel the first rule that holds and says something of that
 * channel. A rule that is wrong is passed over and flagged, never thrown. An element is hidden only when it is certain:
 * what cannot be said of it is shown.
 */
export function lookOf(rules: Rules, known: Known | undefined, evaluate: Evaluate): Look {
  let failed = false;
  const test = (when: unknown) => {
    try {
      return holds(when, known, evaluate);
    } catch {
      failed = true;
      return undefined;
    }
  };
  const matching = records(rules.appearance).filter((rule) => test((rule as { when?: unknown }).when) === true);
  const channel = (name: string) =>
    matching.map((rule) => (rule as Readonly<Record<string, unknown>>)[name]).find((v) => v !== undefined);
  const visibility = channel('visibility');
  return {
    fill: str(channel('fill')),
    stroke: str(channel('stroke')),
    icon: str(channel('icon')),
    blink: channel('blink') === true,
    badge: str(channel('badge')),
    visible: visibility !== false && (rules.visibleWhen === undefined || test(rules.visibleWhen) !== false),
    failed,
  };
}
