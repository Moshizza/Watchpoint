import { useT } from '@watchpoint/i18n';
import { ArrowDown, ArrowUp, ChevronDown, ChevronRight, Trash2 } from 'lucide-react';
import { useState } from 'react';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import type { EditableStep } from './automationTypes.ts';
import {
  allSteps,
  changeOutcomes,
  changeStep,
  ends,
  freeId,
  heldFlows,
  insertStep,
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
import { controlId } from './parts.tsx';
import { newStep, StepForm } from './stepForms.tsx';
import {
  AddStep,
  problemsAt,
  TestMark,
  useStepSummary,
  useStepType,
  useWayTitle,
  type FlowProps,
} from './stepView.tsx';

/**
 * The steps of an automation or of a step that holds others, one below the other (AUT §9): the ways of a decision are
 * indented, and each says where it goes on when that is not the next step below.
 */
export function StepsEditor(props: FlowProps) {
  const t = useT('app');
  const typeText = useStepType();
  const summary = useStepSummary();
  const wayTitle = useWayTitle();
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
    const messages = problemsAt(parts, step, at, isOpen);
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
              <TestMark mark={props.marks?.get(step.id)} />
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
              `${name}: ${wayTitle(step, way.branch)}`,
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

/** One way of a decision, indented, with its outcome as the title. */
function WayBox(props: { step: StepNode; branch: string; children: React.ReactNode }) {
  const { step, branch } = props;
  const title = useWayTitle()(step, branch);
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
