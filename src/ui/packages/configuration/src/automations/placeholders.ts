import { deviceTriggers, type AutomationDocument } from './automationTypes.ts';
import { stepsBefore, type StepNode } from './flow.ts';
import { isMembers, textOf } from './parts.tsx';

/** What a trigger gives beside `time` (AUT §4.1). */
const triggerMembers: Readonly<Record<string, readonly string[]>> = {
  event: ['event', 'severity'],
  alarm: ['alarm', 'transition', 'rule', 'ruleKey', 'priority'],
  commandResult: ['command', 'commandId', 'outcome'],
  manual: ['user'],
  called: ['caller', 'callerRun', 'alarm'],
  webhook: ['request'],
  maintenance: ['change', 'period', 'wholeSite'],
  scriptEvent: ['event', 'severity'],
};

/** What a step gives to those after it. */
const stepMembers: Readonly<Record<string, readonly string[]>> = {
  command: ['succeeded', 'failed', 'total'],
  raiseAlarm: ['alarm'],
  startAutomation: ['run'],
  snapshot: ['taken', 'failed'],
  bookmark: ['marked', 'failed'],
  showOnScreens: ['reached'],
  askOperator: ['answer', 'answered', 'answeredBy'],
};

const namesOf = (rows: unknown) =>
  (Array.isArray(rows) ? (rows as unknown[]) : [])
    .filter(isMembers)
    .map((row) => textOf(row['name']))
    .filter((name) => name !== '');

const triggerOf = (document: AutomationDocument) => (isMembers(document['trigger']) ? document['trigger'] : {});

/** Whether the run knows an alarm when it starts. */
export const hasTriggerAlarm = (document: AutomationDocument): boolean =>
  ['alarm', 'called'].includes(textOf(triggerOf(document)['kind']));

/**
 * The names a placeholder can have at a step, as the service resolves them (AUT §4.1); without a step, those that are known
 * when a run starts. `payloadOf` says what the events of the chosen devices carry.
 */
export function placeholderNames(
  document: AutomationDocument,
  step?: StepNode,
  payloadOf: (event: string) => readonly string[] = () => [],
): string[] {
  const trigger = triggerOf(document);
  const kind = textOf(trigger['kind']);
  const events = kind === 'event' && Array.isArray(trigger['events']) ? (trigger['events'] as unknown[]) : [];
  return [
    ...(deviceTriggers.includes(kind) ? ['deviceName', 'device', 'type', 'location'] : []),
    'time',
    ...(triggerMembers[kind] ?? []),
    ...(kind === 'schedule' && trigger['when'] === 'calendar' ? ['edge'] : []),
    ...new Set(events.flatMap((event) => payloadOf(textOf(event)).map((field) => `payload.${field}`))),
    ...namesOf(trigger['parameters']).map((name) => `parameters.${name}`),
  ]
    .map((name) => `trigger.${name}`)
    .concat(
      step === undefined
        ? []
        : [
            ...namesOf(document['variables']).map((name) => `vars.${name}`),
            ...stepsBefore(document, step.id).flatMap((before) =>
              (stepMembers[before.type] ?? []).map((name) => `steps.${before.id}.${name}`),
            ),
          ],
    );
}

/** The alarms a step can be about: that of the start, and those that steps before it raised. */
export const alarmNames = (document: AutomationDocument, step: StepNode): string[] => [
  ...(hasTriggerAlarm(document) ? ['trigger.alarm'] : []),
  ...stepsBefore(document, step.id)
    .filter((before) => before.type === 'raiseAlarm')
    .map((before) => `steps.${before.id}.alarm`),
];

/** The placeholder being written at `caret`: where it begins, and what is there of its name. */
export function openPlaceholder(text: string, caret: number): { from: number; typed: string } | undefined {
  const match = /\{\{\s*([\w.]*)$/.exec(text.slice(0, caret));
  return match === null ? undefined : { from: match.index, typed: match[1] ?? '' };
}

/** The text with the placeholder at `from` … `caret` written out, and where the caret stands then. */
export function completePlaceholder(text: string, from: number, caret: number, name: string) {
  // What is left of a name that was changed in its middle goes with it.
  const rest = text.slice(caret).replace(/^[\w.]*\s*(\}\})?/, '');
  const written = `${text.slice(0, from)}{{${name}}}`;
  return { text: written + rest, caret: written.length };
}
