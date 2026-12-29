import type { LocalizedName } from '../shared/configApi.ts';
import type { AutomationDocument } from './automationTypes.ts';
import { isMembers, textOf } from './parts.tsx';

/** One thing a template asks for (AUT §9.1). */
export interface TemplateAsk {
  name: string;
  kind: 'location' | 'devices' | 'people' | 'audience' | 'timeOfDay' | 'duration' | 'number' | 'yesNo';
  label: LocalizedName;
  hint?: LocalizedName | null;
  optional: boolean;
  capabilities?: string[] | null;
  default?: string | null;
  min?: unknown;
  max?: unknown;
  /** Asked only when this other question was answered with something, and not with no; then it has to be answered. */
  when?: string | null;
}

/** An automation with gaps (`GET /automation-templates`). */
export interface AutomationTemplate {
  key: string;
  name: LocalizedName;
  description: LocalizedName;
  notes: LocalizedName[];
  asks: TemplateAsk[];
  document: AutomationDocument;
}

export type Answers = Readonly<Record<string, unknown>>;

/** What the devices chosen for a question can do, by its name. */
export type Capabilities = Readonly<Record<string, ReadonlySet<string>>>;

/** What stands in the fields at the start. */
export const firstAnswers = (template: AutomationTemplate): Answers =>
  Object.fromEntries(template.asks.flatMap((ask) => (ask.default == null ? [] : [[ask.name, ask.default] as const])));

/** Whether an answer says something: a list or group of people with nobody in it does not. */
function isGiven(value: unknown): boolean {
  if (Array.isArray(value)) {
    return value.length > 0;
  }
  return isMembers(value) ? Object.values(value).some(isGiven) : value !== undefined && value !== '';
}

/** Whether an answer wants the part of the document that hangs on it. */
const isWanted = (value: unknown) => value !== false && isGiven(value);

/** The questions that count with these answers. */
export const askedNow = (template: AutomationTemplate, answers: Answers): TemplateAsk[] =>
  template.asks.filter((ask) => ask.when == null || isWanted(answers[ask.when]));

/** What still has to be answered before anything is made. */
export const missingAnswers = (template: AutomationTemplate, answers: Answers): TemplateAsk[] =>
  askedNow(template, answers).filter((ask) => {
    const value = answers[ask.name];
    if (!isGiven(value)) {
      return !ask.optional;
    }
    return (
      ask.kind === 'number' &&
      (typeof value !== 'number' ||
        !Number.isFinite(value) ||
        (typeof ask.min === 'number' && value < ask.min) ||
        (typeof ask.max === 'number' && value > ask.max))
    );
  });

const whole = /^\$\{([a-z][a-zA-Z]*)\}$/;
const gap = /\$\{([a-z][a-zA-Z]*)\}/g;

/**
 * The document of the template with the answers in its gaps: `${name}` alone is the answer as it is, within a text its
 * characters, and `{ $text }` a text in the language of whoever makes the automation. A member whose answer was left empty
 * is left out, and so is a member or a part of a list `{ $if: name, … }` whose question was not answered, or with no. `{ $kinds }` is the condition for the capability the chosen devices have; for several kinds of devices each
 * condition stands behind `has(device.…)`. One for a capability that none of them has would be refused. A gap nobody was asked about is an error: it must never become a target that means everything.
 */
export function fillTemplate(
  template: AutomationTemplate,
  answers: Answers,
  capabilities: Capabilities,
  language: string,
): AutomationDocument {
  const optional = new Set(template.asks.filter((ask) => ask.optional).map((ask) => ask.name));
  const isThere = (node: unknown) => {
    if (!isMembers(node) || !('$if' in node)) {
      return true;
    }
    const name = textOf(node['$if']);
    if (!isGiven(answers[name]) && !optional.has(name)) {
      throw new Error(`${template.key}: no answer to ${name}`);
    }
    return isWanted(answers[name]);
  };
  const fill = (node: unknown): unknown => {
    if (typeof node === 'string') {
      const alone = whole.exec(node)?.[1];
      if (alone !== undefined) {
        const value = answers[alone];
        if (isGiven(value)) {
          return structuredClone(value);
        }
        if (optional.has(alone)) {
          return undefined;
        }
        throw new Error(`${template.key}: no answer to ${alone}`);
      }
      return node.replace(gap, (_, name: string) => {
        const value = answers[name];
        if (typeof value !== 'string' && typeof value !== 'number') {
          throw new Error(`${template.key}: no answer to ${name}`);
        }
        return String(value);
      });
    }
    if (Array.isArray(node)) {
      return (node as unknown[]).filter(isThere).map(fill);
    }
    if (!isMembers(node)) {
      return node;
    }
    if (isMembers(node['$text'])) {
      const text = node['$text'] as unknown as LocalizedName;
      return fill(text.translations?.[language] ?? text.default);
    }
    if (isMembers(node['$kinds'])) {
      const { of, conditions } = node['$kinds'] as { of: string; conditions: Record<string, string> };
      const parts = Object.entries(conditions).filter(([capability]) => capabilities[of]?.has(capability) === true);
      if (parts.length === 0) {
        throw new Error(`${template.key}: no condition for ${of}`);
      }
      return parts.length === 1
        ? parts[0]?.[1]
        : parts.map(([capability, condition]) => `(has(device.${capability}) && ${condition})`).join(' || ');
    }
    return Object.fromEntries(
      Object.entries(node).flatMap(([name, value]) => {
        const filled = name === '$if' || !isThere(value) ? undefined : fill(value);
        return filled === undefined ? [] : [[name, filled]];
      }),
    );
  };
  return fill(template.document) as AutomationDocument;
}

/** The questions whose devices decide a condition of the template. */
export function kindsAsked(node: unknown): string[] {
  if (Array.isArray(node)) {
    return (node as unknown[]).flatMap(kindsAsked);
  }
  if (!isMembers(node)) {
    return [];
  }
  return isMembers(node['$kinds']) ? [textOf(node['$kinds']['of'])] : Object.values(node).flatMap(kindsAsked);
}

/** A key that no automation has. */
export function freeKey(base: string, keys: readonly string[]): string {
  let key = base;
  for (let count = 2; keys.includes(key); count += 1) {
    key = `${base}-${String(count)}`;
  }
  return key;
}
