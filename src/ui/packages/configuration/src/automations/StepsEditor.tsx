import type { ExpressionEnvironment } from '@watchpoint/expressions';
import { useT } from '@watchpoint/i18n';
import { ArrowDown, ArrowUp, ChevronDown, ChevronRight, Trash2 } from 'lucide-react';
import { useId, useState } from 'react';
import { durationText } from '../alarms/summary.ts';
import { useExpressionText } from '../alarms/queries.ts';
import { FieldProblems, type EditorParts } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { useNameText } from '../registry/queries.ts';
import type { LocalizedName } from '../shared/configApi.ts';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { editableSteps, type AutomationDocument, type EditableStep } from './automationTypes.ts';
import {
  allSteps,
  changeOutcomes,
  changeStep,
  ends,
  freeId,
  insertStep,
  knownTypes,
  listFlow,
  moveStep,
  removeStep,
  setExit,
  stepsOf,
  stepsUnder,
  type Block,
  type Exit,
  type FlowDocument,
  type ListedStep,
  type Place,
  type StepNode,
} from './flow.ts';
import { controlId, isMembers, textOf } from './parts.tsx';
import { useListedAutomations } from './queries.ts';
import { commandText, newStep, shownFields, StepForm } from './stepForms.tsx';

interface FlowProps {
  flow: FlowDocument;
  /** Where the flow stands in the document; empty for the automation itself. */
  pointer: string;
  parts: EditorParts;
  document: AutomationDocument;
  env: ExpressionEnvironment;
  onChange(flow: FlowDocument): void;
}

const isEditable = (type: string): type is EditableStep => (editableSteps as readonly string[]).includes(type);

/** The name of a type of step; one this version does not know is called by the word of the document. */
function useStepType() {
  const t = useT('app');
  return (type: string) => (knownTypes.has(type) ? t(`config.automations.steps.types.${type}`) : type);
}

/** What a step does, in a few words beside its name. */
function useStepSummary() {
  const text = useExpressionText();
  const nameText = useNameText();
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
        return durationText(textOf(step['duration']));
      case 'setVariable':
        return textOf(step['variable']) === '' ? '' : `${textOf(step['variable'])} = ${textOf(step['value'])}`;
      case 'raiseAlarm':
        return textOf(step['text']);
      case 'notify':
        return textOf(step['subject']);
      case 'updateAlarm':
        return textOf(step['comment']);
      case 'comment':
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
function AddStep(props: { place: string; onAdd(type: EditableStep): void }) {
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

/** The flows a step holds: its `body`, or its `branches` with a name (AUT §4). */
function heldFlows(
  step: StepNode,
): { path: string; name?: string; flow: FlowDocument; put(flow: FlowDocument): StepNode }[] {
  if ((step.type === 'repeat' || step.type === 'try') && isMembers(step['body'])) {
    return [{ path: 'body', flow: step['body'], put: (body) => ({ ...step, body }) }];
  }
  const { branches } = step;
  return step.type === 'parallel' && Array.isArray(branches)
    ? (branches as unknown[]).flatMap((branch, at) =>
        isMembers(branch)
          ? [
              {
                path: `branches/${at}`,
                name: textOf(branch['name']),
                flow: branch,
                put: (flow: FlowDocument) => ({
                  ...step,
                  branches: (branches as unknown[]).map((other, index) => (index === at ? flow : other)),
                }),
              },
            ]
          : [],
      )
    : [];
}

/**
 * The steps of an automation or of a step that holds others, one below the other (AUT §9): the ways of a decision are
 * indented, and each says where it goes on when that is not the next step below.
 */
export function StepsEditor(props: FlowProps) {
  const t = useT('app');
  const typeText = useStepType();
  const summary = useStepSummary();
  const { flow, pointer, parts, document, env, onChange } = props;
  const [open, setOpen] = useState<ReadonlySet<string>>(new Set());
  const [refused, setRefused] = useState(false);
  const [removing, setRemoving] = useState<string | undefined>(undefined);
  const list = listFlow(flow);
  const steps = stepsOf(flow);
  const nodes = Array.isArray(flow['nodes']) ? (flow['nodes'] as unknown[]) : [];
  const nameOf = (id: string) => {
    // Also of a step that another one holds: it is named when that one is removed.
    const step = allSteps(flow).find((candidate) => candidate.id === id);
    return step === undefined ? id : `${typeText(step.type)} (${id})`;
  };

  const apply = (next: FlowDocument | undefined) => {
    setRefused(next === undefined);
    if (next !== undefined) {
      onChange(next);
    }
  };
  const toggle = (id: string) => {
    const next = new Set(open);
    if (!next.delete(id)) {
      next.add(id);
    }
    setOpen(next);
  };
  const add = (place: Place, block: Block, type: EditableStep) => {
    const id = freeId(document, type);
    const last = steps.find((step) => step.id === block.steps.at(-1)?.id);
    const next = insertStep(flow, place, block.steps.length - (ends(last) ? 1 : 0), newStep(type, id, document));
    apply(next);
    if (next !== undefined) {
      setOpen(new Set([...open, id]));
    }
  };
  const remove = (id: string) => {
    if (stepsUnder(flow, id).length > 1 && removing !== id) {
      setRemoving(id);
      return;
    }
    setRemoving(undefined);
    apply(removeStep(flow, id));
  };

  const row = (listed: ListedStep, isListed: boolean, following: string | undefined) => {
    const step = steps.find((candidate) => candidate.id === listed.id);
    if (step === undefined) {
      return null;
    }
    const at = `${pointer}/nodes/${nodes.indexOf(step)}`;
    const isOpen = open.has(step.id);
    const claimed = !isOpen
      ? []
      : [
          ...(isEditable(step.type) ? shownFields[step.type] : []),
          ...heldFlows(step).flatMap((held) => (held.name === undefined ? [] : [`${held.path}/name`])),
        ];
    // Problems of the fields stand at the fields while these are open, all others here.
    const messages = Object.entries(parts.errors)
      .filter(([path]) => path === at || path.startsWith(`${at}/`))
      .filter(([path]) => !claimed.some((field) => path === `${at}/${field}` || path.startsWith(`${at}/${field}/`)))
      .filter(([path]) => !(isOpen && heldFlows(step).some((held) => path.startsWith(`${at}/${held.path}/nodes/`))))
      .map(([, message]) => message);
    const name = nameOf(step.id);
    const panel = `${controlId(at)}-form`;
    return (
      <li key={step.id} className="flex flex-col gap-2" data-testid={`step-${step.id}`}>
        <div className="flex flex-col gap-2 rounded border border-wp-border p-2">
          <div className="flex flex-wrap items-center gap-2 text-sm">
            <button
              type="button"
              className="flex min-w-0 flex-1 items-center gap-2 text-start"
              aria-expanded={isOpen}
              aria-controls={panel}
              onClick={() => {
                toggle(step.id);
              }}
            >
              {isOpen ? (
                <ChevronDown aria-hidden="true" className="size-4 shrink-0" />
              ) : (
                <ChevronRight aria-hidden="true" className="size-4 shrink-0 rtl:rotate-180" />
              )}
              <span className="font-medium">{typeText(step.type)}</span>
              <bdi className="truncate text-wp-text-muted">{summary(step)}</bdi>
              <code dir="ltr" className="ms-auto text-xs text-wp-text-muted">
                {step.id}
              </code>
            </button>
            {isListed ? (
              <>
                <button
                  type="button"
                  className={buttonClass}
                  aria-label={t('config.automations.steps.moveUp', { step: name })}
                  disabled={moveStep(flow, step.id, -1) === undefined}
                  onClick={() => {
                    apply(moveStep(flow, step.id, -1));
                  }}
                >
                  <ArrowUp aria-hidden="true" className="size-4" />
                </button>
                <button
                  type="button"
                  className={buttonClass}
                  aria-label={t('config.automations.steps.moveDown', { step: name })}
                  disabled={moveStep(flow, step.id, 1) === undefined}
                  onClick={() => {
                    apply(moveStep(flow, step.id, 1));
                  }}
                >
                  <ArrowDown aria-hidden="true" className="size-4" />
                </button>
              </>
            ) : null}
            <button
              type="button"
              className={buttonClass}
              aria-label={t('config.automations.steps.remove', { step: name })}
              onClick={() => {
                remove(step.id);
              }}
            >
              <Trash2 aria-hidden="true" className="size-4" />
            </button>
          </div>
          <FieldProblems messages={messages} />
          {isOpen ? (
            <div id={panel} className="flex flex-col gap-3 border-t border-wp-border pt-2" data-testid="step-form">
              <StepForm
                step={step}
                pointer={at}
                parts={parts}
                document={document}
                env={env}
                filled={new Set(listed.ways.filter((way) => way.block.steps.length > 0).map((way) => way.branch))}
                onChange={(next) => {
                  apply(changeOutcomes(flow, step.id, next));
                }}
              />
              {heldFlows(step).map((held) => (
                <section
                  key={held.path}
                  className="flex flex-col gap-2"
                  aria-label={`${name} ${held.name ?? ''}`.trim()}
                >
                  <h4 className="text-sm font-medium">
                    {(held.name ?? '') === '' ? t('config.automations.steps.body') : <bdi>{held.name}</bdi>}
                  </h4>
                  <StepsEditor
                    {...props}
                    flow={held.flow}
                    pointer={`${at}/${held.path}`}
                    onChange={(next) => {
                      onChange(changeStep(flow, step.id, held.put(next)));
                    }}
                  />
                </section>
              ))}
            </div>
          ) : null}
        </div>
        {listed.ways.map((way) => (
          <WayBox key={way.branch} step={step} branch={way.branch}>
            {blockList(
              way.block,
              { step: step.id, branch: way.branch },
              following,
              `${name}: ${caseText(step, way.branch) ?? way.branch}`,
            )}
          </WayBox>
        ))}
      </li>
    );
  };

  const exitChoice = (block: Block, place: Place, following: string | undefined, label: string) => {
    const last = steps.find((step) => step.id === block.steps.at(-1)?.id);
    // A step at which the run ends goes nowhere, and a decision says it with its ways.
    if (ends(last) || (block.steps.at(-1)?.ways.length ?? 0) > 0) {
      return null;
    }
    const value = typeof block.exit === 'object' ? `at:${block.exit.at}` : block.exit;
    const all: { value: string; exit: Exit; text: string }[] = [
      {
        value: 'next',
        exit: 'next',
        text:
          following === undefined
            ? t('config.automations.steps.exits.over')
            : t('config.automations.steps.exits.next', { step: nameOf(following) }),
      },
      ...(following === undefined
        ? []
        : [{ value: 'stop', exit: 'stop' as Exit, text: t('config.automations.steps.exits.stop') }]),
      ...steps
        .filter((step) => step.id !== following)
        .map((step) => ({
          value: `at:${step.id}`,
          exit: { at: step.id },
          text: t('config.automations.steps.exits.at', { step: nameOf(step.id) }),
        })),
    ];
    const exits = all.filter(
      (candidate) => candidate.value === value || setExit(flow, place, candidate.exit) !== undefined,
    );
    return (
      <label className="flex flex-wrap items-center gap-2 text-sm text-wp-text-muted">
        {t('config.automations.steps.then')}
        <select
          aria-label={t('config.automations.steps.exit', { way: label })}
          className={fieldClass}
          value={value}
          onChange={(event) => {
            const chosen = exits.find((candidate) => candidate.value === event.target.value);
            if (chosen !== undefined) {
              apply(setExit(flow, place, chosen.exit));
            }
          }}
        >
          {exits.map((candidate) => (
            <option key={candidate.value} value={candidate.value}>
              {candidate.text}
            </option>
          ))}
        </select>
      </label>
    );
  };

  const blockList = (block: Block, place: Place, below: string | undefined, label: string) => {
    const leaves = block.exit === 'next' ? below : block.exit === 'stop' ? undefined : block.exit.at;
    return (
      <>
        {block.steps.length === 0 ? null : (
          <ol className="flex flex-col gap-2">
            {block.steps.map((listed, index) => row(listed, true, block.steps[index + 1]?.id ?? leaves))}
          </ol>
        )}
        {place.step === undefined ? null : exitChoice(block, place, below, label)}
        <AddStep
          place={label}
          onAdd={(type) => {
            add(place, block, type);
          }}
        />
      </>
    );
  };

  const gone = removing === undefined ? [] : stepsUnder(flow, removing).slice(1);
  return (
    <div className="flex flex-col gap-2" data-testid="steps">
      {list === undefined ? (
        <>
          <p role="note" className="text-sm text-wp-text-muted">
            {t('config.automations.steps.noList')}
          </p>
          <ol className="flex flex-col gap-2">
            {steps.map((step) => row({ id: step.id, ways: [] }, false, undefined))}
          </ol>
        </>
      ) : (
        blockList(list, {}, undefined, t('config.automations.sections.steps'))
      )}
      {refused ? (
        <p role="alert" className="text-sm text-wp-state-alarm">
          {t('config.automations.steps.refused')}
        </p>
      ) : null}
      {removing === undefined ? null : (
        <Dialog
          title={t('config.automations.steps.removeTitle', { step: nameOf(removing) })}
          onClose={() => {
            setRemoving(undefined);
          }}
          footer={
            <button
              type="button"
              className={primaryButtonClass}
              onClick={() => {
                remove(removing);
              }}
            >
              {t('config.automations.steps.removeAll')}
            </button>
          }
        >
          <p className="text-sm">{t('config.automations.steps.removeText', { count: gone.length })}</p>
          <ul className="list-disc ps-5 text-sm">
            {gone.map((id) => (
              <li key={id}>{nameOf(id)}</li>
            ))}
          </ul>
        </Dialog>
      )}
    </div>
  );
}

/** The value a way of a `switch` is for: its name says nothing to a person. */
function caseText(step: StepNode, branch: string): string | undefined {
  const cases = step.type === 'switch' && Array.isArray(step['cases']) ? (step['cases'] as unknown[]) : [];
  const equals = cases.filter(isMembers).find((given) => given['branch'] === branch)?.['equals'];
  return equals === undefined ? undefined : JSON.stringify(equals);
}

const branchTexts = new Set(['then', 'else', 'met', 'timeout', 'done', 'failed', 'default']);

/** One way of a decision, indented, with its outcome as the title. */
function WayBox(props: { step: StepNode; branch: string; children: React.ReactNode }) {
  const t = useT('app');
  const { step, branch } = props;
  const known = branchTexts.has(branch) && (step.type !== 'switch' || branch === 'default');
  const title = known ? t(`config.automations.steps.branches.${branch}`) : (caseText(step, branch) ?? branch);
  return (
    <section
      className="ms-6 flex flex-col gap-2 border-s-2 border-wp-border ps-3"
      data-testid={`way-${step.id}-${branch}`}
      aria-label={title}
    >
      <h4 className="text-sm font-medium">
        <bdi>{title}</bdi>
      </h4>
      {props.children}
    </section>
  );
}
