import type { ExpressionEnvironment } from '@watchpoint/expressions';
import { useCulture, useT } from '@watchpoint/i18n';
import { useId, useState } from 'react';
import { useExpressionText } from '../alarms/queries.ts';
import { durationText } from '../alarms/summary.ts';
import type { EditorParts } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { useNameText } from '../registry/queries.ts';
import type { LocalizedName } from '../shared/configApi.ts';
import { buttonClass } from '../shared/Dialog.tsx';
import { editableSteps, type AutomationDocument, type EditableStep } from './automationTypes.ts';
import { heldFlows, knownTypes, type FlowDocument, type StepNode } from './flow.ts';
import { isMembers, textOf } from './parts.tsx';
import { useListedAutomations } from './queries.ts';
import { commandText, shownFields } from './stepForms.tsx';
import type { StepMark, StepMarks } from './trial.ts';

/** What the list of the steps and their drawing work on. */
export interface FlowProps {
  flow: FlowDocument;
  /** Where the flow stands in the document; empty for the automation itself. */
  pointer: string;
  parts: EditorParts;
  document: AutomationDocument;
  env: ExpressionEnvironment;
  /** What the last test did at the steps. */
  marks?: StepMarks | undefined;
  onChange(flow: FlowDocument): void;
}

export const isEditable = (type: string): type is EditableStep => (editableSteps as readonly string[]).includes(type);

/** The name of a type of step; one this version does not know is called by the word of the document. */
export function useStepType() {
  const t = useT('app');
  return (type: string) => (knownTypes.has(type) ? t(`config.automations.steps.types.${type}`) : type);
}

/** What a step does, in a few words beside its name. */
export function useStepSummary() {
  const text = useExpressionText();
  const nameText = useNameText();
  const { culture } = useCulture();
  const { list } = useListedAutomations();
  return (step: StepNode): string => {
    switch (step.type) {
      case 'command':
        return textOf(step['command']) === '' ? '' : commandText(text, textOf(step['command']));
      case 'if':
      case 'waitUntil':
        return textOf(step['condition']);
      case 'switch':
        return textOf(step['value']);
      case 'wait':
        return durationText(textOf(step['duration']), culture);
      case 'setVariable':
        return textOf(step['variable']) === '' ? '' : `${textOf(step['variable'])} = ${textOf(step['value'])}`;
      case 'raiseAlarm':
        return textOf(step['text']);
      case 'notify':
        return textOf(step['subject']);
      case 'updateAlarm':
        return textOf(step['comment']);
      case 'comment':
      case 'bookmark':
      case 'showOnScreens':
        return textOf(step['text']);
      case 'closeAlarm':
        return textOf(step['report']);
      case 'askOperator':
        return isMembers(step['text']) ? textOf(step['text']['default']) : '';
      case 'startAutomation':
        return nameText(
          list.find((automation) => automation.id === step['automationId'])?.document['name'] as
            LocalizedName | undefined,
        );
      case 'repeat':
        return typeof step['count'] === 'number' ? `× ${String(step['count'])}` : '';
      case 'end':
        return textOf(step['message']);
      default:
        return '';
    }
  };
}

/** A new step at the end of a list, before the step at which the run ends. */
export function AddStep(props: { place: string; onAdd(type: EditableStep): void }) {
  const t = useT('app');
  const id = useId();
  const [type, setType] = useState<EditableStep>('command');
  return (
    <div className="flex flex-wrap items-center gap-2 text-sm" data-testid="add-step">
      <label htmlFor={id} className="sr-only">
        {t('config.automations.steps.newType', { place: props.place })}
      </label>
      <select
        id={id}
        className={fieldClass}
        value={type}
        onChange={(event) => {
          setType(event.target.value as EditableStep);
        }}
      >
        {editableSteps.map((candidate) => (
          <option key={candidate} value={candidate}>
            {t(`config.automations.steps.types.${candidate}`)}
          </option>
        ))}
      </select>
      <button
        type="button"
        className={buttonClass}
        aria-label={t('config.automations.steps.addTo', { place: props.place })}
        onClick={() => {
          props.onAdd(type);
        }}
      >
        {t('config.automations.steps.add')}
      </button>
    </div>
  );
}

/** The value a way of a `switch` is for: its name says nothing to a person. */
export function caseText(step: StepNode, branch: string): string | undefined {
  const cases = step.type === 'switch' && Array.isArray(step['cases']) ? (step['cases'] as unknown[]) : [];
  const equals = cases.filter(isMembers).find((given) => given['branch'] === branch)?.['equals'];
  return equals === undefined ? undefined : JSON.stringify(equals);
}

const branchTexts = new Set(['then', 'else', 'met', 'timeout', 'done', 'failed', 'default']);

/** The name of an outcome: a word everybody knows, or the value it is for. */
export function useWayTitle() {
  const t = useT('app');
  return (step: StepNode, branch: string): string =>
    branchTexts.has(branch) && (step.type !== 'switch' || branch === 'default')
      ? t(`config.automations.steps.branches.${branch}`)
      : (caseText(step, branch) ?? branch);
}

/**
 * The messages that stand at a step. While its form is open, those of its fields stand at the fields, and those of the steps
 * it holds at these.
 */
export function problemsAt(parts: EditorParts, step: StepNode, at: string, isOpen: boolean): string[] {
  const held = isOpen ? heldFlows(step) : [];
  const claimed = !isOpen
    ? []
    : [
        ...(isEditable(step.type) ? shownFields[step.type] : []),
        ...held.flatMap((one) => (one.name === undefined ? [] : [`${one.path}/name`])),
      ];
  return Object.entries(parts.errors)
    .filter(([path]) => path === at || path.startsWith(`${at}/`))
    .filter(([path]) => !claimed.some((field) => path === `${at}/${field}` || path.startsWith(`${at}/${field}/`)))
    .filter(([path]) => !held.some((one) => path.startsWith(`${at}/${one.path}/nodes/`)))
    .map(([, message]) => message);
}

/** What the last test did at a step: when it was its turn, and how it ended. */
export function TestMark(props: { mark: StepMark | undefined }) {
  const t = useT('app');
  const { mark } = props;
  if (mark === undefined) {
    return null;
  }
  const { number, times, state } = mark;
  const said = t(`config.automations.test.marks.${state}`, { number, times });
  return (
    <span
      role="img"
      aria-label={said}
      title={said}
      className={`shrink-0 rounded border px-1 text-xs ${
        state === 'failed' ? 'border-wp-state-alarm-fg text-wp-state-alarm-fg' : 'border-wp-accent text-wp-text'
      }`}
    >
      {number} {state === 'failed' ? '✗' : state === 'done' ? '✓' : '…'}
    </span>
  );
}
