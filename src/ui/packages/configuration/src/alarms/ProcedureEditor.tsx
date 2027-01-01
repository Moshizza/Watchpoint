import { useT } from '@watchpoint/i18n';
import { ProcedureRunner, TabLink, useTabs, type Procedure, type ProcedureAnswers } from '@watchpoint/operation';
import { Button, Checkbox, Field, IconButton, LocalizedNameInput, Select, Table, TextInput } from '@watchpoint/ui';
import { ArrowDown, ArrowUp, GripVertical, Plus, Trash2 } from 'lucide-react';
import { useEffect, useId, useState, type DragEvent, type KeyboardEvent } from 'react';
import { useParams } from 'react-router';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { FieldProblems, ObjectEditor, type EditorParts } from '../forms/ObjectEditor.tsx';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import type { LocalizedName } from '../shared/configApi.ts';
import { usePermission } from '../shared/usePermission.ts';
import { NameField } from '../registry/fields.tsx';
import { useNameText } from '../registry/queries.ts';
import { procedureStepKinds, type ProcedureStepDocument, type ProcedureStepKind } from './alarmApi.ts';
import { DurationField, EditorSection } from './alarmFields.tsx';
import { newProcedureDocument, procedureObjectType } from './alarmTypes.ts';
import { useManualAutomations, useProcedureRecords } from './queries.ts';
import { member, moved, setDocumentMember } from './RuleSections.tsx';

const emptyName = (): LocalizedName => ({ default: '', translations: {} });

/** The default parameters of a step kind (what ALM §12 requires of it). */
export function parametersOf(kind: ProcedureStepKind): Record<string, unknown> | null {
  switch (kind) {
    case 'checklist':
      return { items: [emptyName()] };
    case 'question':
      return {
        choices: [
          { value: 'yes', label: emptyName() },
          { value: 'no', label: emptyName() },
        ],
      };
    case 'input':
      return { type: 'text' };
    case 'call':
      return { contactSource: 'location' };
    case 'action':
      return { command: { path: '' } };
    case 'wait':
      return { duration: 'PT1M' };
    default:
      return null;
  }
}

/** A step id not used yet (`step-<n>`, ALM §12: `^[a-z0-9-]{1,32}$`). */
export function nextStepId(steps: readonly ProcedureStepDocument[]): string {
  let index = steps.length + 1;
  while (steps.some((step) => step.id === `step-${index}`)) {
    index += 1;
  }
  return `step-${index}`;
}

/** Choices of a question (or a choice input): value and localized label. */
function ChoicesEditor(props: {
  choices: { value: string; label: LocalizedName | string }[];
  onChange(choices: { value: string; label: LocalizedName | string }[]): void;
  disabled: boolean;
}) {
  const t = useT('app');
  return (
    <div className="flex flex-col gap-1" data-testid="step-choices">
      {props.choices.map((choice, index) => (
        <div key={index} className="flex flex-wrap items-center gap-2">
          <TextInput
            aria-label={t('config.alarms.procedures.choiceValue', { index: index + 1 })}
            size="sm"
            className="w-28!"
            disabled={props.disabled}
            value={choice.value}
            onChange={(event) => {
              props.onChange(props.choices.map((c, at) => (at === index ? { ...c, value: event.target.value } : c)));
            }}
          />
          <LocalizedNameInput
            label={t('config.alarms.procedures.choiceLabel', { index: index + 1 })}
            value={typeof choice.label === 'string' ? { default: choice.label } : choice.label}
            onChange={(label) => {
              props.onChange(
                props.choices.map((c, at) => (at === index ? { ...c, label: { translations: {}, ...label } } : c)),
              );
            }}
          />
          <IconButton
            variant="quiet"
            label={t('config.alarms.list.remove')}
            size="sm"
            disabled={props.disabled || props.choices.length <= 1}
            onClick={() => {
              props.onChange(props.choices.filter((_, at) => at !== index));
            }}
          >
            <Trash2 aria-hidden="true" />
          </IconButton>
        </div>
      ))}
      <Button
        size="sm"
        className="self-start"
        icon={<Plus aria-hidden="true" />}
        disabled={props.disabled}
        onClick={() => {
          props.onChange([...props.choices, { value: `choice-${props.choices.length + 1}`, label: emptyName() }]);
        }}
      >
        {t('config.alarms.procedures.addChoice')}
      </Button>
    </div>
  );
}

/** The kind-specific parameters of a step. */
function StepParameters(props: {
  step: ProcedureStepDocument;
  onChange(parameters: Record<string, unknown> | null): void;
  disabled: boolean;
}) {
  const t = useT('app');
  const parameters = props.step.parameters ?? {};
  const set = (key: string, value: unknown) => {
    props.onChange({ ...parameters, [key]: value });
  };
  switch (props.step.kind) {
    case 'checklist': {
      const items = (parameters['items'] as (LocalizedName | string)[] | undefined) ?? [];
      return (
        <div className="flex flex-col gap-1" data-testid="step-items">
          {items.map((item, index) => (
            <div key={index} className="flex items-center gap-2">
              <LocalizedNameInput
                label={t('config.alarms.procedures.itemText', { index: index + 1 })}
                value={typeof item === 'string' ? { default: item } : item}
                onChange={(label) => {
                  set(
                    'items',
                    items.map((current, at) => (at === index ? { translations: {}, ...label } : current)),
                  );
                }}
              />
              <IconButton
                variant="quiet"
                label={t('config.alarms.list.remove')}
                size="sm"
                disabled={props.disabled || items.length <= 1}
                onClick={() => {
                  set(
                    'items',
                    items.filter((_, at) => at !== index),
                  );
                }}
              >
                <Trash2 aria-hidden="true" />
              </IconButton>
            </div>
          ))}
          <Button
            size="sm"
            className="self-start"
            icon={<Plus aria-hidden="true" />}
            disabled={props.disabled || items.length >= 50}
            onClick={() => {
              set('items', [...items, emptyName()]);
            }}
          >
            {t('config.alarms.procedures.addItem')}
          </Button>
        </div>
      );
    }
    case 'question':
      return (
        <ChoicesEditor
          choices={(parameters['choices'] as { value: string; label: LocalizedName }[] | undefined) ?? []}
          disabled={props.disabled}
          onChange={(choices) => {
            set('choices', choices);
          }}
        />
      );
    case 'input': {
      const type = (parameters['type'] as string | undefined) ?? 'text';
      return (
        <div className="flex flex-col gap-1">
          <Field label={t('config.alarms.procedures.inputType')} className="max-w-xs">
            <Select
              size="sm"
              className="w-auto!"
              disabled={props.disabled}
              value={type}
              onChange={(event) => {
                props.onChange(
                  event.target.value === 'choice'
                    ? { type: 'choice', choices: [{ value: 'choice-1', label: emptyName() }] }
                    : { type: event.target.value },
                );
              }}
            >
              {(['text', 'number', 'choice', 'photo'] as const).map((value) => (
                <option key={value} value={value}>
                  {t(`config.alarms.procedures.inputTypes.${value}`)}
                </option>
              ))}
            </Select>
          </Field>
          {type === 'choice' ? (
            <ChoicesEditor
              choices={(parameters['choices'] as { value: string; label: LocalizedName }[] | undefined) ?? []}
              disabled={props.disabled}
              onChange={(choices) => {
                set('choices', choices);
              }}
            />
          ) : null}
        </div>
      );
    }
    case 'call': {
      const source = (parameters['contactSource'] as string | undefined) ?? 'location';
      return (
        <div className="flex flex-wrap items-center gap-2">
          <Select
            aria-label={t('config.alarms.procedures.contactSource')}
            size="sm"
            className="w-auto!"
            disabled={props.disabled}
            value={source}
            onChange={(event) => {
              props.onChange({ contactSource: event.target.value });
            }}
          >
            <option value="location">{t('config.alarms.procedures.contactLocation')}</option>
            <option value="fixed">{t('config.alarms.procedures.contactFixed')}</option>
          </Select>
          {source === 'fixed' ? (
            <TextInput
              aria-label={t('config.alarms.procedures.phone')}
              size="sm"
              className="w-auto!"
              disabled={props.disabled}
              value={(parameters['phone'] as string | undefined) ?? ''}
              onChange={(event) => {
                set('phone', event.target.value);
              }}
            />
          ) : null}
        </div>
      );
    }
    case 'action': {
      return <ActionParameters parameters={parameters} disabled={props.disabled} onChange={props.onChange} />;
    }
    case 'wait':
      return (
        <DurationField
          label={t('config.alarms.procedures.wait')}
          value={(parameters['duration'] as string | undefined) ?? 'PT1M'}
          maxSeconds={24 * 3600}
          disabled={props.disabled}
          onChange={(duration) => {
            set('duration', duration ?? 'PT1M');
          }}
        />
      );
    default:
      return null;
  }
}

/** What an action step does: a device command, or an automation that is started by hand (ALM §12). */
function ActionParameters(props: {
  parameters: Record<string, unknown>;
  disabled: boolean | undefined;
  onChange(parameters: Record<string, unknown>): void;
}) {
  const t = useT('app');
  const text = useNameText();
  const automations = useManualAutomations();
  const command = (props.parameters['command'] as { path?: string } | undefined) ?? {};
  const automation = props.parameters['automation'] as string | undefined;
  const known = automations.data ?? [];
  return (
    <div className="flex flex-wrap items-center gap-2">
      <Select
        aria-label={t('config.alarms.procedures.actionKind')}
        size="sm"
        className="w-auto!"
        disabled={props.disabled}
        value={automation === undefined ? 'command' : 'automation'}
        onChange={(event) => {
          props.onChange(
            event.target.value === 'command' ? { command: { path: '' } } : { automation: known[0]?.id ?? '' },
          );
        }}
      >
        <option value="command">{t('config.alarms.procedures.actionCommand')}</option>
        <option value="automation">{t('config.alarms.procedures.actionAutomation')}</option>
      </Select>
      {automation === undefined ? (
        <TextInput
          aria-label={t('config.alarms.procedures.command')}
          size="sm"
          className="w-auto!"
          disabled={props.disabled}
          value={command.path ?? ''}
          onChange={(event) => {
            props.onChange({ command: { ...command, path: event.target.value } });
          }}
        />
      ) : (
        <Select
          aria-label={t('config.alarms.procedures.automation')}
          size="sm"
          className="w-auto!"
          disabled={props.disabled}
          value={automation}
          onChange={(event) => {
            // What the other one was given does not fit this one.
            props.onChange({ automation: event.target.value });
          }}
        >
          {known.some((a) => a.id === automation) ? null : <option value={automation}>{automation}</option>}
          {known.map((a) => (
            <option key={a.id} value={a.id}>
              {text(a.name)}
            </option>
          ))}
        </Select>
      )}
    </div>
  );
}

/** The answers that lead somewhere else: "if the answer is X, go to step Y" (steps in between are skipped). */
function BranchesEditor(props: {
  step: ProcedureStepDocument;
  later: readonly ProcedureStepDocument[];
  onChange(branches: { answer: string; gotoStepId: string }[] | null): void;
  disabled: boolean;
  labelOf(step: ProcedureStepDocument): string;
}) {
  const t = useT('app');
  const choices = ((props.step.parameters?.['choices'] as { value: string }[] | undefined) ?? []).map((c) => c.value);
  const branches = props.step.branches ?? [];
  const set = (next: { answer: string; gotoStepId: string }[]) => {
    props.onChange(next.length === 0 ? null : next);
  };
  return (
    <div className="flex flex-col gap-1" data-testid={`branches-${props.step.id}`}>
      <span className="text-sm text-wp-text-muted">{t('config.alarms.procedures.branchesHelp')}</span>
      {branches.map((branch, index) => (
        <div key={index} className="flex flex-wrap items-center gap-2">
          <Select
            aria-label={t('config.alarms.procedures.branchAnswer', { index: index + 1 })}
            size="sm"
            className="w-auto!"
            disabled={props.disabled}
            value={branch.answer}
            onChange={(event) => {
              set(branches.map((b, at) => (at === index ? { ...b, answer: event.target.value } : b)));
            }}
          >
            {choices.map((choice) => (
              <option key={choice} value={choice}>
                {choice}
              </option>
            ))}
          </Select>
          <Select
            aria-label={t('config.alarms.procedures.branchTarget', { index: index + 1 })}
            size="sm"
            className="w-auto!"
            disabled={props.disabled}
            value={branch.gotoStepId}
            onChange={(event) => {
              set(branches.map((b, at) => (at === index ? { ...b, gotoStepId: event.target.value } : b)));
            }}
          >
            {props.later.map((step) => (
              <option key={step.id} value={step.id}>
                {props.labelOf(step)}
              </option>
            ))}
          </Select>
          <IconButton
            variant="quiet"
            label={t('config.alarms.list.remove')}
            size="sm"
            disabled={props.disabled}
            onClick={() => {
              set(branches.filter((_, at) => at !== index));
            }}
          >
            <Trash2 aria-hidden="true" />
          </IconButton>
        </div>
      ))}
      <Button
        size="sm"
        className="self-start"
        icon={<Plus aria-hidden="true" />}
        disabled={props.disabled || choices.length === 0 || props.later.length === 0}
        onClick={() => {
          set([...branches, { answer: choices[0] ?? '', gotoStepId: props.later[props.later.length - 1]?.id ?? '' }]);
        }}
      >
        {t('config.alarms.procedures.addBranch')}
      </Button>
    </div>
  );
}

/**
 * The ordered steps (UIF-U-084…086): kind, localized label, mandatory flag, kind parameters, branches; reorder by
 * dragging a step or with Alt+↑/Alt+↓ on its handle (and the move buttons).
 */
function StepsEditor(props: { parts: EditorParts }) {
  const t = useT('app');
  const text = useNameText();
  const parts = props.parts;
  const steps = member<ProcedureStepDocument[]>(parts, 'steps') ?? [];
  const [dragging, setDragging] = useState<number | undefined>(undefined);
  const [announcement, setAnnouncement] = useState('');
  const disabled = parts.readOnly;
  const set = (next: ProcedureStepDocument[]) => {
    setDocumentMember(parts, 'steps', next);
  };
  const setStep = (index: number, step: ProcedureStepDocument) => {
    set(steps.map((current, at) => (at === index ? step : current)));
  };
  const labelOf = (step: ProcedureStepDocument) => {
    const label = text(step.label);
    return label === '' ? step.id : label;
  };
  const move = (from: number, to: number) => {
    if (to < 0 || to >= steps.length || from === to) {
      return;
    }
    set(moved(steps, from, to));
    const step = steps[from];
    if (step !== undefined) {
      setAnnouncement(
        t('config.alarms.procedures.moved', { step: labelOf(step), position: to + 1, count: steps.length }),
      );
    }
  };
  const onHandleKey = (index: number) => (event: KeyboardEvent<HTMLButtonElement>) => {
    if (event.altKey && event.key === 'ArrowUp') {
      event.preventDefault();
      move(index, index - 1);
    } else if (event.altKey && event.key === 'ArrowDown') {
      event.preventDefault();
      move(index, index + 1);
    }
  };
  const onDrop = (index: number) => (event: DragEvent<HTMLLIElement>) => {
    event.preventDefault();
    if (dragging !== undefined) {
      move(dragging, index);
    }
    setDragging(undefined);
  };
  return (
    <div className="flex flex-col gap-2" data-testid="procedure-steps">
      <p className="sr-only" role="status" aria-live="polite" data-testid="move-announcement">
        {announcement}
      </p>
      <ol className="flex flex-col gap-2">
        {steps.map((step, index) => (
          // Dropping is the pointer shortcut; the handle's Alt+Arrow keys and the move buttons do the same by keyboard.
          // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions
          <li
            key={step.id}
            data-testid={`step-${step.id}`}
            className="flex flex-col gap-2 rounded border border-wp-border bg-wp-surface-raised p-3"
            onDragOver={(event) => {
              event.preventDefault();
            }}
            onDrop={onDrop(index)}
          >
            <div className="flex flex-wrap items-center gap-2">
              <Button
                size="sm"
                icon={<GripVertical aria-hidden="true" />}
                draggable={!disabled}
                disabled={disabled}
                className="cursor-grab! px-2! tabular-nums"
                aria-label={t('config.alarms.procedures.handle', { step: labelOf(step), position: index + 1 })}
                data-testid={`handle-${step.id}`}
                onDragStart={(event) => {
                  event.dataTransfer.effectAllowed = 'move';
                  setDragging(index);
                }}
                onDragEnd={() => {
                  setDragging(undefined);
                }}
                onKeyDown={onHandleKey(index)}
              >
                {index + 1}
              </Button>
              <Select
                aria-label={t('config.alarms.procedures.kind', { position: index + 1 })}
                size="sm"
                className="w-auto!"
                disabled={disabled}
                value={step.kind}
                onChange={(event) => {
                  const kind = event.target.value as ProcedureStepKind;
                  setStep(index, { ...step, kind, parameters: parametersOf(kind), branches: null });
                }}
              >
                {procedureStepKinds.map((kind) => (
                  <option key={kind} value={kind}>
                    {t(`config.alarms.procedures.kinds.${kind}`)}
                  </option>
                ))}
              </Select>
              <Checkbox
                disabled={disabled}
                checked={step.mandatory}
                onChange={(event) => {
                  setStep(index, { ...step, mandatory: event.target.checked });
                }}
              >
                {t('config.alarms.procedures.mandatory')}
              </Checkbox>
              <IconButton
                variant="quiet"
                label={t('config.alarms.list.moveUp')}
                size="sm"
                disabled={disabled || index === 0}
                onClick={() => {
                  move(index, index - 1);
                }}
              >
                <ArrowUp aria-hidden="true" />
              </IconButton>
              <IconButton
                variant="quiet"
                label={t('config.alarms.list.moveDown')}
                size="sm"
                disabled={disabled || index === steps.length - 1}
                onClick={() => {
                  move(index, index + 1);
                }}
              >
                <ArrowDown aria-hidden="true" />
              </IconButton>
              <IconButton
                variant="quiet"
                label={t('config.alarms.list.remove')}
                size="sm"
                disabled={disabled || steps.length <= 1}
                onClick={() => {
                  set(steps.filter((_, at) => at !== index));
                }}
              >
                <Trash2 aria-hidden="true" />
              </IconButton>
            </div>
            <div className="flex flex-col gap-1 text-sm">
              <LocalizedNameInput
                label={t('config.alarms.procedures.stepText', { position: index + 1 })}
                value={step.label}
                onChange={(label) => {
                  setStep(index, { ...step, label: { translations: {}, ...label } });
                }}
              />
            </div>
            <StepParameters
              step={step}
              disabled={disabled}
              onChange={(parameters) => {
                setStep(index, { ...step, parameters });
              }}
            />
            {step.kind === 'question' ? (
              <BranchesEditor
                step={step}
                later={steps.slice(index + 1)}
                disabled={disabled}
                labelOf={labelOf}
                onChange={(branches) => {
                  setStep(index, { ...step, branches });
                }}
              />
            ) : null}
            <FieldProblems messages={parts.messagesUnder(`/steps/${index}`)} />
          </li>
        ))}
      </ol>
      <FieldProblems messages={parts.messagesAt('/steps')} />
      <Button
        size="sm"
        className="self-start"
        icon={<Plus aria-hidden="true" />}
        disabled={disabled || steps.length >= 100}
        onClick={() => {
          set([...steps, { id: nextStepId(steps), kind: 'instruction', label: emptyName(), mandatory: true }]);
        }}
      >
        {t('config.alarms.procedures.addStep')}
      </Button>
    </div>
  );
}

/** The procedure as an operator will run it (UIO `ProcedureRunner`, read-only test mode: answers stay here). */
function ProcedurePreview(props: { parts: EditorParts; id: string }) {
  const t = useT('app');
  const [answers, setAnswers] = useState<ProcedureAnswers>({});
  const procedure: Procedure = {
    id: props.id,
    name: member<LocalizedName>(props.parts, 'name') ?? '',
    steps: (member<ProcedureStepDocument[]>(props.parts, 'steps') ?? []) as Procedure['steps'],
    version: 0,
  };
  return (
    <div className="flex flex-col gap-2" data-testid="procedure-preview">
      <ProcedureRunner
        procedure={procedure}
        answers={answers}
        alarmDevice={null}
        testMode
        onAnswer={(stepId, value) => {
          setAnswers({ ...answers, [stepId]: { value } });
        }}
      />
      <Button
        size="sm"
        className="self-start"
        onClick={() => {
          setAnswers({});
        }}
      >
        {t('config.alarms.procedures.resetPreview')}
      </Button>
    </div>
  );
}

/**
 * `/config/procedures/:id` (UIF §9 ProcedureEditor): name and ordered steps (instruction, checklist, question with
 * choices and branches, input, call, action, wait; localized texts, mandatory flag), reorder by drag-and-drop or
 * keyboard, and a preview with the operator's procedure runner. `?new=1` creates.
 */
export function ProcedureEditor() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const { currentPath } = useTabs();
  const isNew = new URLSearchParams(currentPath.split('?')[1] ?? '').get('new') === '1';
  const canEdit = usePermission('config.alarms.edit').allowed;
  return (
    <ObjectEditor
      objectType={procedureObjectType}
      id={id}
      title={t('config.alarms.types.procedure')}
      isNew={isNew}
      readOnly={!canEdit}
    >
      {(parts) => <ProcedureForm parts={parts} id={id} isNew={isNew} />}
    </ObjectEditor>
  );
}

function ProcedureForm(props: { parts: EditorParts; id: string; isNew: boolean }) {
  const t = useT('app');
  const { parts } = props;
  const empty = Object.keys(parts.value).length === 0;
  useEffect(() => {
    if (props.isNew && empty) {
      parts.setValue(newProcedureDocument() as unknown as Record<string, unknown>);
    }
    // Only an empty new document is filled.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [props.isNew, empty]);
  const headingId = useId();
  return (
    <div className="grid gap-4 lg:grid-cols-[2fr_1fr]">
      <div className="flex flex-col gap-4">
        <NameField parts={parts} label={t('config.alarms.general.name')} />
        <EditorSection title={t('config.alarms.procedures.steps')}>
          <StepsEditor parts={parts} />
        </EditorSection>
      </div>
      <aside aria-labelledby={headingId} className="flex flex-col gap-2">
        <h3 id={headingId} className="text-base font-semibold">
          {t('config.alarms.procedures.preview')}
        </h3>
        <ProcedurePreview parts={parts} id={props.id} />
      </aside>
    </div>
  );
}

/** `/config/procedures`: the procedures with their step count; create. */
export function ProceduresPage() {
  const t = useT('app');
  const text = useNameText();
  const procedures = useProcedureRecords();
  const { draft } = useDrafts();
  const { navigate } = useTabs();
  const canEdit = usePermission('config.alarms.edit').allowed;
  return (
    <ConfigPage
      path="/config/procedures"
      title={t('config.sections.procedures')}
      error={procedures.error}
      toolbar={
        canEdit ? (
          <Button
            variant="primary"
            icon={<Plus aria-hidden="true" />}
            disabled={draft === undefined}
            onClick={() => {
              navigate(`/config/procedures/${crypto.randomUUID()}?new=1`);
            }}
          >
            {t('config.alarms.procedures.new')}
          </Button>
        ) : null
      }
    >
      <Table data-testid="procedures-table">
        <thead>
          <tr>
            <th scope="col">{t('config.alarms.general.name')}</th>
            <th scope="col">{t('config.alarms.procedures.steps')}</th>
          </tr>
        </thead>
        <tbody>
          {(procedures.data ?? []).map((procedure) => (
            <tr key={procedure.id} data-testid={`procedure-${procedure.id}`}>
              <td>
                <TabLink
                  to={`/config/procedures/${procedure.id}`}
                  className="inline-flex min-h-8 items-center underline"
                >
                  <DraftLabel objectRef={{ type: procedureObjectType.type, id: procedure.id }}>
                    {text(procedure.name)}
                  </DraftLabel>
                </TabLink>
              </td>
              <td>{procedure.steps.length}</td>
            </tr>
          ))}
        </tbody>
      </Table>
    </ConfigPage>
  );
}
