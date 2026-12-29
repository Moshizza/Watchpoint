import { parseLocalInputString } from '@watchpoint/ui';
import type { Problem } from '../shared/configApi.ts';
import type { AutomationDocument } from './automationTypes.ts';
import type { StepNode } from './flow.ts';
import { isMembers, textOf } from './parts.tsx';
import { placeholderNames } from './placeholders.ts';

/** The dry run of an automation (`POST /automations/{id}/test`, AUT §8). */
export interface TestEffect {
  kind: string;
  command?: string | null;
  arguments?: Record<string, unknown> | null;
  deviceCount?: number | null;
  refusedCount?: number | null;
  devices?: { id: string; name: string | null; refuses: boolean }[] | null;
  change?: string | null;
  automationId?: string | null;
  subject?: string | null;
  text?: string | null;
  /** How long something is shown. */
  seconds?: number | null;
}
export interface TestStep {
  number: number;
  step: string;
  startedAt: string;
  completedAt: string | null;
  branch: string | null;
  error: string | null;
  effects: TestEffect[];
}
export interface TestRun {
  status: string;
  error: string | null;
  message: string | null;
  startedAt: string;
  finishedAt: string;
  steps: TestStep[];
  stepCount: number;
  failureAlarm: TestEffect | null;
  assumed: { what: string; name: string | null }[];
}
export interface TestAnswer {
  problems: Pick<Problem, 'severity' | 'code' | 'args' | 'path'>[];
  run: TestRun | null;
}

/** What a dry run did at a step, for the list and the drawing. */
export interface StepMark {
  /** When it was its turn, first. */
  number: number;
  times: number;
  state: 'done' | 'failed' | 'unfinished';
  /** The outcomes it took; `undefined` is the one end of a step without outcomes. */
  ways: ReadonlySet<string | undefined>;
}
export type StepMarks = ReadonlyMap<string, StepMark>;

export function marksOf(run: TestRun): StepMarks {
  const marks = new Map<string, StepMark>();
  for (const step of run.steps) {
    const before = marks.get(step.step);
    marks.set(step.step, {
      number: before?.number ?? step.number,
      times: (before?.times ?? 0) + 1,
      // The last time counts.
      state: step.error !== null ? 'failed' : step.completedAt === null ? 'unfinished' : 'done',
      ways: new Set([...(before?.ways ?? []), step.branch ?? undefined]),
    });
  }
  return marks;
}

/** A value the start gives, to fill in for a test. */
export interface StartField {
  /** As in a placeholder, without `trigger.`: `outcome`, `payload.direction`, `parameters.door`. */
  name: string;
  type: 'bool' | 'int' | 'decimal' | 'string' | 'timestamp' | 'duration';
  choices?: readonly string[];
  required?: boolean;
}

const severities = ['normal', 'normalActive', 'warning', 'offline', 'fault', 'alarm'];
const wireTypes: Readonly<Record<string, StartField['type']>> = {
  boolean: 'bool',
  integer: 'int',
  number: 'decimal',
  timestamp: 'timestamp',
  duration: 'duration',
};
const byDevice = new Set(['device', 'deviceName', 'type', 'location']);
const wordsOf = (value: unknown): string[] => (Array.isArray(value) ? (value as unknown[]).map(textOf) : []);

/**
 * What a tester can say about the start: what is asked for at it, and of the rest what the automation uses. The device is
 * chosen for itself.
 */
export function startFields(
  document: AutomationDocument,
  payloadOf: (event: string) => readonly string[],
  fieldOf: (event: string, field: string) => Record<string, unknown> | undefined,
): StartField[] {
  const trigger = isMembers(document['trigger']) ? document['trigger'] : {};
  const written = JSON.stringify(document);
  const events = wordsOf(trigger['events']);
  const parameters = (Array.isArray(trigger['parameters']) ? (trigger['parameters'] as unknown[]) : []).filter(
    isMembers,
  );
  return placeholderNames(document, undefined, payloadOf)
    .map((name) => name.slice('trigger.'.length))
    .filter((name) => !byDevice.has(name))
    .flatMap((name): StartField[] => {
      const [group, field] = name.split('.');
      if (group === 'parameters') {
        const asked = parameters.find((row) => row['name'] === field);
        const type = textOf(asked?.['type']);
        return [
          {
            name,
            type: type === 'bool' || type === 'int' || type === 'decimal' ? type : 'string',
            required: asked?.['required'] === true,
          },
        ];
      }
      if (!new RegExp(`trigger\\.${name.replace('.', '\\.')}(?![\\w])`).test(written)) {
        return [];
      }
      if (group === 'payload') {
        const schema = events.map((event) => fieldOf(event, field ?? '')).find((found) => found !== undefined);
        const choices = wordsOf(schema?.['enum']);
        return [
          {
            name,
            type: wireTypes[textOf(schema?.['type'])] ?? 'string',
            ...(choices.length === 0 ? {} : { choices }),
          },
        ];
      }
      const choices: Readonly<Record<string, readonly string[]>> = {
        event: events,
        severity: severities,
        transition: wordsOf(trigger['transitions']),
        outcome: wordsOf(trigger['outcomes']),
        edge: ['start', 'end'],
        change: ['started', 'ended'],
      };
      return [
        {
          name,
          type: name === 'time' ? 'timestamp' : name === 'priority' ? 'int' : name === 'wholeSite' ? 'bool' : 'string',
          ...((choices[name] ?? []).length === 0 ? {} : { choices: choices[name] }),
        },
      ];
    });
}

/** The `trigger` of the request; what is not filled in is left out, and the answer says that it was empty. */
export function triggerBody(
  fields: readonly StartField[],
  values: Readonly<Record<string, string>>,
  device: string | undefined,
  /** A time is what a clock in the zone of the user shows, as the events beside it are. */
  timeZone: string,
): Record<string, unknown> {
  const body: Record<string, unknown> = device === undefined ? {} : { device };
  for (const { name, type } of fields) {
    const text = values[name] ?? '';
    if (text === '') {
      continue;
    }
    const at = type === 'timestamp' ? parseLocalInputString(text, timeZone) : undefined;
    const value =
      type === 'bool'
        ? text === 'true'
        : type === 'int' || type === 'decimal'
          ? Number(text)
          : at !== undefined && !Number.isNaN(at.getTime())
            ? at.toISOString()
            : text;
    const [group = '', field] = name.split('.');
    if (field === undefined) {
      body[group] = value;
    } else {
      body[group] = { ...(body[group] as object | undefined), [field]: value };
    }
  }
  return body;
}

/** What a tester can say about a step: `failed`, `timedOut`, `met`, `answer:<key>`, or `text` for an answer in own words. */
export function choicesAt(step: StepNode): string[] {
  switch (step.type) {
    case 'command':
      return ['failed', 'timedOut'];
    case 'startAutomation':
      return step['await'] === 'finished' ? ['failed', 'timedOut'] : ['failed'];
    case 'raiseAlarm':
    case 'updateAlarm':
    case 'comment':
    case 'closeAlarm':
    case 'notify':
    case 'snapshot':
    case 'bookmark':
    case 'showOnScreens':
      return ['failed'];
    case 'waitUntil':
      return ['met', 'timedOut'];
    case 'askOperator': {
      const options = Array.isArray(step['options']) ? (step['options'] as unknown[]).filter(isMembers) : [];
      return step['kind'] === 'text'
        ? ['text']
        : (step['kind'] === 'choose' ? options.map((option) => textOf(option['key'])) : ['yes', 'no']).map(
            (key) => `answer:${key}`,
          );
    }
    default:
      return [];
  }
}

/** One choice as the service takes it. */
export function outcomeOf(choice: string, text: string): { outcome: string; answer?: string } {
  return choice === 'text'
    ? { outcome: 'succeeded', answer: text }
    : choice.startsWith('answer:')
      ? { outcome: 'succeeded', answer: choice.slice('answer:'.length) }
      : { outcome: choice === 'met' ? 'succeeded' : choice };
}
