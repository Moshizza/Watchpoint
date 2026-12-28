import { useT } from '@watchpoint/i18n';
import { SchemaForm } from '@watchpoint/ui';
import { useId, useState } from 'react';
import { FieldProblems, type EditorParts } from '../forms/ObjectEditor.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { useNameText } from '../registry/queries.ts';
import { actionForms } from './actionForms.ts';
import {
  actionKinds,
  actionOn,
  bandOf,
  escalationWhen,
  type ActionKind,
  type AlarmActionSpec,
  type EscalationStep,
  type LifecyclePolicy,
  type PriorityBand,
  type ProcedureRecord,
  type UserGroupRecord,
} from './alarmApi.ts';
import { NotifyForm } from './NotifyForm.tsx';
import { AlarmField, DurationField, isoSeconds } from './alarmFields.tsx';
import { WorkstationsPick } from '../shared/WorkstationsPick.tsx';

/** One member of the edited document. */
export function member<T>(parts: EditorParts, key: string): T | undefined {
  return parts.value[key] as T | undefined;
}

/** Sets one member of the edited document; `undefined` removes it. */
export function setDocumentMember(parts: EditorParts, key: string, value: unknown): void {
  const next = { ...parts.value };
  if (value === undefined) {
    Reflect.deleteProperty(next, key);
  } else {
    next[key] = value;
  }
  parts.setValue(next);
}

/** The translated name of a priority band, the band's own name when there is no text. */
export function useBandText(): (band: PriorityBand | undefined) => string {
  const t = useT('app');
  return (band) => {
    if (band === undefined) {
      return '';
    }
    const key = `config.alarms.bands.${band.name}`;
    const text = t(key);
    return text.startsWith('⟦') || text === key ? band.name : text;
  };
}

/**
 * Priority 1 (most urgent) to 1000 as a slider with the site's named bands, and the number (UIF-U-073): the band the
 * value falls in is shown next to it.
 */
export function PriorityField(props: {
  value: number | undefined;
  onChange(value: number): void;
  bands: readonly PriorityBand[];
  messages: readonly string[];
  disabled?: boolean | undefined;
  label: string;
  id: string;
}) {
  const t = useT('app');
  const bandText = useBandText();
  const value = props.value ?? 300;
  const listId = useId();
  return (
    <div className="flex flex-col gap-1 text-sm" data-testid="priority-field">
      <label htmlFor={props.id} className="font-medium">
        {props.label}
      </label>
      <div className="flex items-center gap-2">
        <input
          id={props.id}
          type="range"
          min={1}
          max={1000}
          list={listId}
          disabled={props.disabled}
          value={value}
          aria-valuetext={t('config.alarms.general.priorityValue', {
            value,
            band: bandText(bandOf(value, props.bands)),
          })}
          onChange={(event) => {
            props.onChange(Number(event.target.value));
          }}
        />
        <input
          type="number"
          min={1}
          max={1000}
          aria-label={t('config.alarms.general.priorityNumber')}
          className={`${fieldClass} w-20`}
          disabled={props.disabled}
          value={value}
          onChange={(event) => {
            props.onChange(Number(event.target.value));
          }}
        />
        <span data-testid="priority-band">{bandText(bandOf(value, props.bands))}</span>
      </div>
      <datalist id={listId}>
        {props.bands.map((band) => (
          <option key={band.name} value={band.min} label={bandText(band)} />
        ))}
      </datalist>
      <FieldProblems messages={props.messages} />
    </div>
  );
}

const day = 24 * 3600;

/** Start/end delays, acknowledgement, report, auto-close, repetition, maximum shelve (UIF-U-080). */
export function LifecycleSection(props: { parts: EditorParts }) {
  const t = useT('app');
  const parts = props.parts;
  const lifecycle = member<LifecyclePolicy>(parts, 'lifecycle') ?? {
    acknowledgeRequired: true,
    reportRequired: false,
    autoCloseWhenResolvedAndAcknowledged: true,
    allowCloseWhileActive: false,
    repeat: 'counter',
  };
  const setLifecycle = (next: Partial<LifecyclePolicy>) => {
    setDocumentMember(parts, 'lifecycle', { ...lifecycle, ...next });
  };
  const flag = (key: keyof LifecyclePolicy) => (
    <label key={key} className="flex items-center gap-2 text-sm">
      <input
        type="checkbox"
        disabled={parts.readOnly}
        checked={lifecycle[key] === true}
        onChange={(event) => {
          setLifecycle({ [key]: event.target.checked });
        }}
      />
      {t(`config.alarms.lifecycle.${key}`)}
    </label>
  );
  return (
    <div className="flex flex-col gap-3" data-testid="lifecycle">
      <div className="flex flex-wrap gap-4">
        <DurationField
          label={t('config.alarms.lifecycle.startDelay')}
          value={member<string>(parts, 'startDelay') ?? 'PT0S'}
          maxSeconds={day}
          pointer="/startDelay"
          messages={parts.messagesAt('/startDelay')}
          disabled={parts.readOnly}
          onChange={(value) => {
            setDocumentMember(parts, 'startDelay', value ?? 'PT0S');
          }}
        />
        <DurationField
          label={t('config.alarms.lifecycle.endDelay')}
          value={member<string>(parts, 'endDelay') ?? 'PT0S'}
          maxSeconds={day}
          pointer="/endDelay"
          messages={parts.messagesAt('/endDelay')}
          disabled={parts.readOnly}
          onChange={(value) => {
            setDocumentMember(parts, 'endDelay', value ?? 'PT0S');
          }}
        />
        <DurationField
          label={t('config.alarms.lifecycle.maxShelve')}
          value={lifecycle.maxShelve}
          optional
          maxSeconds={30 * day}
          pointer="/lifecycle/maxShelve"
          messages={parts.messagesAt('/lifecycle/maxShelve')}
          disabled={parts.readOnly}
          onChange={(value) => {
            setLifecycle({ maxShelve: value });
          }}
        />
      </div>
      {flag('acknowledgeRequired')}
      {flag('reportRequired')}
      {flag('autoCloseWhenResolvedAndAcknowledged')}
      {flag('allowCloseWhileActive')}
      <label className="flex items-center gap-2 text-sm">
        {t('config.alarms.lifecycle.repeat')}
        <select
          className={fieldClass}
          disabled={parts.readOnly}
          value={lifecycle.repeat}
          onChange={(event) => {
            setLifecycle({ repeat: event.target.value === 'newAlarm' ? 'newAlarm' : 'counter' });
          }}
        >
          <option value="counter">{t('config.alarms.lifecycle.repeats.counter')}</option>
          <option value="newAlarm">{t('config.alarms.lifecycle.repeats.newAlarm')}</option>
        </select>
      </label>
    </div>
  );
}

/** Group checkboxes (audience, escalation notifications, pop-ups). */
export function GroupsPick(props: {
  legend: string;
  groups: readonly UserGroupRecord[];
  value: readonly string[];
  onChange(value: string[]): void;
  disabled?: boolean | undefined;
  testId?: string;
}) {
  const legendId = useId();
  return (
    <fieldset className="flex flex-col gap-1 text-sm" aria-labelledby={legendId} data-testid={props.testId}>
      <legend id={legendId} className="font-medium">
        {props.legend}
      </legend>
      <div className="flex flex-wrap gap-2">
        {props.groups.map((group) => (
          <label key={group.id} className="flex items-center gap-1">
            <input
              type="checkbox"
              disabled={props.disabled}
              checked={props.value.includes(group.id)}
              onChange={(event) => {
                props.onChange(
                  event.target.checked ? [...props.value, group.id] : props.value.filter((id) => id !== group.id),
                );
              }}
            />
            {group.name}
          </label>
        ))}
      </div>
    </fieldset>
  );
}

/** Steps out of order: each must start later than the one before (server: `alarms.rule.escalation_order`). */
export function escalationOutOfOrder(steps: readonly EscalationStep[]): number[] {
  const out: number[] = [];
  for (let index = 1; index < steps.length; index += 1) {
    const before = isoSeconds(steps[index - 1]?.after) ?? 0;
    const current = isoSeconds(steps[index]?.after) ?? 0;
    if (current <= before) {
      out.push(index);
    }
  }
  return out;
}

/** Moves item `from` of a list to `to`. */
export function moved<T>(list: readonly T[], from: number, to: number): T[] {
  const next = [...list];
  const [item] = next.splice(from, 1);
  if (item !== undefined) {
    next.splice(to, 0, item);
  }
  return next;
}

/** The ordered escalation steps (UIF-U-081): reorder, sort by delay, out-of-order steps flagged. */
export function EscalationEditor(props: { parts: EditorParts; groups: readonly UserGroupRecord[] }) {
  const t = useT('app');
  const parts = props.parts;
  const steps = member<EscalationStep[]>(parts, 'escalation') ?? [];
  const set = (next: EscalationStep[]) => {
    setDocumentMember(parts, 'escalation', next);
  };
  const setStep = (index: number, step: EscalationStep) => {
    set(steps.map((current, at) => (at === index ? step : current)));
  };
  const outOfOrder = escalationOutOfOrder(steps);
  return (
    <div className="flex flex-col gap-2" data-testid="escalation">
      {outOfOrder.length === 0 ? null : (
        <div role="alert" className="flex items-center gap-2 text-sm" data-testid="escalation-order">
          {t('config.alarms.escalation.outOfOrder')}
          <button
            type="button"
            className={buttonClass}
            disabled={parts.readOnly}
            onClick={() => {
              set([...steps].sort((a, b) => (isoSeconds(a.after) ?? 0) - (isoSeconds(b.after) ?? 0)));
            }}
          >
            {t('config.alarms.escalation.sort')}
          </button>
        </div>
      )}
      <ol className="flex flex-col gap-2">
        {steps.map((step, index) => (
          <li
            key={index}
            className="flex flex-col gap-2 rounded border border-wp-border p-2"
            data-testid={`escalation-step-${index}`}
            data-out-of-order={outOfOrder.includes(index) ? 'true' : undefined}
          >
            <div className="flex flex-wrap items-end gap-3">
              <DurationField
                label={t('config.alarms.escalation.after', { index: index + 1 })}
                value={step.after}
                maxSeconds={day}
                messages={parts.messagesAt(`/escalation/${index}/after`)}
                disabled={parts.readOnly}
                onChange={(after) => {
                  setStep(index, { ...step, after: after ?? 'PT0S' });
                }}
              />
              <label className="flex flex-col gap-1 text-sm">
                {t('config.alarms.escalation.when')}
                <select
                  className={fieldClass}
                  disabled={parts.readOnly}
                  value={step.when}
                  onChange={(event) => {
                    setStep(index, { ...step, when: event.target.value as EscalationStep['when'] });
                  }}
                >
                  {escalationWhen.map((when) => (
                    <option key={when} value={when}>
                      {t(`config.alarms.escalation.whens.${when}`)}
                    </option>
                  ))}
                </select>
              </label>
              <label className="flex flex-col gap-1 text-sm">
                {t('config.alarms.escalation.raisePriorityTo')}
                <input
                  type="number"
                  min={1}
                  max={1000}
                  className={`${fieldClass} w-24`}
                  disabled={parts.readOnly}
                  value={step.raisePriorityTo ?? ''}
                  onChange={(event) => {
                    setStep(index, {
                      ...step,
                      raisePriorityTo: event.target.value === '' ? null : Number(event.target.value),
                    });
                  }}
                />
              </label>
              {step.when === 'repeatedCount' ? (
                <label className="flex flex-col gap-1 text-sm">
                  {t('config.alarms.escalation.repeatCount')}
                  <input
                    type="number"
                    min={2}
                    className={`${fieldClass} w-24`}
                    disabled={parts.readOnly}
                    value={step.repeatCountThreshold ?? ''}
                    onChange={(event) => {
                      setStep(index, {
                        ...step,
                        repeatCountThreshold: event.target.value === '' ? null : Number(event.target.value),
                      });
                    }}
                  />
                </label>
              ) : null}
              <label className="flex items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  disabled={parts.readOnly}
                  checked={step.louderSound}
                  onChange={(event) => {
                    setStep(index, { ...step, louderSound: event.target.checked });
                  }}
                />
                {t('config.alarms.escalation.louderSound')}
              </label>
            </div>
            <GroupsPick
              legend={t('config.alarms.escalation.notifyGroups')}
              groups={props.groups}
              value={step.notifyGroups}
              disabled={parts.readOnly}
              onChange={(notifyGroups) => {
                setStep(index, { ...step, notifyGroups });
              }}
            />
            <FieldProblems messages={parts.messagesAt(`/escalation/${index}`)} />
            <div className="flex gap-2">
              <button
                type="button"
                className={buttonClass}
                disabled={parts.readOnly || index === 0}
                onClick={() => {
                  set(moved(steps, index, index - 1));
                }}
              >
                {t('config.alarms.list.moveUp')}
              </button>
              <button
                type="button"
                className={buttonClass}
                disabled={parts.readOnly || index === steps.length - 1}
                onClick={() => {
                  set(moved(steps, index, index + 1));
                }}
              >
                {t('config.alarms.list.moveDown')}
              </button>
              <button
                type="button"
                className={buttonClass}
                disabled={parts.readOnly}
                onClick={() => {
                  set(steps.filter((_, at) => at !== index));
                }}
              >
                {t('config.alarms.list.remove')}
              </button>
            </div>
          </li>
        ))}
      </ol>
      <FieldProblems messages={parts.messagesAt('/escalation')} />
      <button
        type="button"
        className={`${buttonClass} self-start`}
        disabled={parts.readOnly}
        onClick={() => {
          const last = isoSeconds(steps[steps.length - 1]?.after) ?? 0;
          set([
            ...steps,
            {
              after: `PT${last + 300}S`,
              when: 'notAcknowledged',
              notifyGroups: [],
              louderSound: false,
              raisePriorityTo: null,
            },
          ]);
        }}
      >
        {t('config.alarms.escalation.add')}
      </button>
    </div>
  );
}

/** One action: when it runs, its kind, and the kind's parameter form (UIF-U-082). */
function ActionItem(props: {
  action: AlarmActionSpec;
  index: number;
  onChange(action: AlarmActionSpec): void;
  onRemove(): void;
  groups: readonly UserGroupRecord[];
  messages: readonly string[];
  disabled?: boolean | undefined;
}) {
  const t = useT('app');
  const { action } = props;
  const form = action.kind === 'popup' || action.kind === 'notify' ? undefined : actionForms[action.kind];
  const [flat, setFlat] = useState<Record<string, unknown>>(() => form?.fromParameters(action.parameters) ?? {});
  const groups = Array.isArray(action.parameters['userGroups']) ? (action.parameters['userGroups'] as string[]) : [];
  const workstations = Array.isArray(action.parameters['workstations'])
    ? (action.parameters['workstations'] as string[])
    : [];
  return (
    <li className="flex flex-col gap-2 rounded border border-wp-border p-2" data-testid={`action-${props.index}`}>
      <div className="flex flex-wrap items-center gap-3">
        <label className="flex items-center gap-2 text-sm">
          {t('config.alarms.actions.on')}
          <select
            className={fieldClass}
            disabled={props.disabled}
            value={action.on}
            onChange={(event) => {
              props.onChange({ ...action, on: event.target.value as AlarmActionSpec['on'] });
            }}
          >
            {actionOn.map((on) => (
              <option key={on} value={on}>
                {t(`config.alarms.actions.ons.${on}`)}
              </option>
            ))}
          </select>
        </label>
        <label className="flex items-center gap-2 text-sm">
          {t('config.alarms.actions.kind')}
          <select
            className={fieldClass}
            disabled={props.disabled}
            value={action.kind}
            onChange={(event) => {
              const kind = event.target.value as ActionKind;
              setFlat({});
              props.onChange({ ...action, kind, parameters: kind === 'popup' ? { userGroups: [] } : {} });
            }}
          >
            {actionKinds.map((kind) => (
              <option key={kind} value={kind}>
                {t(`config.alarms.actions.kinds.${kind}`)}
              </option>
            ))}
          </select>
        </label>
        <button type="button" className={buttonClass} disabled={props.disabled} onClick={props.onRemove}>
          {t('config.alarms.list.remove')}
        </button>
      </div>
      {action.kind === 'notify' ? (
        <fieldset disabled={props.disabled} data-testid={`action-${props.index}-form`}>
          <NotifyForm
            parameters={action.parameters}
            onChange={(parameters) => {
              props.onChange({ ...action, parameters });
            }}
          />
        </fieldset>
      ) : form === undefined ? (
        <>
          <GroupsPick
            legend={t('config.alarms.actions.popupGroups')}
            groups={props.groups}
            value={groups}
            disabled={props.disabled}
            testId={`action-${props.index}-groups`}
            onChange={(userGroups) => {
              props.onChange({ ...action, parameters: { ...action.parameters, userGroups } });
            }}
          />
          <WorkstationsPick
            legend={t('config.alarms.actions.popupWorkstations')}
            testId={`action-${props.index}-workstations`}
            value={workstations}
            disabled={props.disabled}
            onChange={(ids) => {
              props.onChange({ ...action, parameters: { ...action.parameters, workstations: ids } });
            }}
          />
          <p className="text-xs text-wp-text-muted">{t('config.alarms.actions.popupHelp')}</p>
        </>
      ) : (
        <fieldset disabled={props.disabled} data-testid={`action-${props.index}-form`}>
          <SchemaForm
            schema={form.schema(t)}
            values={flat}
            onChange={(values) => {
              setFlat(values);
              props.onChange({ ...action, parameters: form.toParameters(values) });
            }}
          />
        </fieldset>
      )}
      <FieldProblems messages={props.messages} />
    </li>
  );
}

/** The rule's actions, each run on a transition (ALM §14). */
export function ActionsEditor(props: { parts: EditorParts; groups: readonly UserGroupRecord[] }) {
  const t = useT('app');
  const parts = props.parts;
  const actions = member<AlarmActionSpec[]>(parts, 'actions') ?? [];
  const set = (next: AlarmActionSpec[]) => {
    setDocumentMember(parts, 'actions', next);
  };
  return (
    <div className="flex flex-col gap-2" data-testid="actions">
      <ul className="flex flex-col gap-2">
        {actions.map((action, index) => (
          <ActionItem
            key={`${index}-${action.kind}`}
            action={action}
            index={index}
            groups={props.groups}
            disabled={parts.readOnly}
            messages={parts.messagesAt(`/actions/${index}`)}
            onChange={(next) => {
              set(actions.map((current, at) => (at === index ? next : current)));
            }}
            onRemove={() => {
              set(actions.filter((_, at) => at !== index));
            }}
          />
        ))}
      </ul>
      <button
        type="button"
        className={`${buttonClass} self-start`}
        disabled={parts.readOnly}
        onClick={() => {
          set([...actions, { on: 'raised', kind: 'popup', parameters: { userGroups: [] } }]);
        }}
      >
        {t('config.alarms.actions.add')}
      </button>
    </div>
  );
}

/** Who sees the rule's alarms: user groups (none = everyone who sees the device). */
export function AudienceEditor(props: { parts: EditorParts; groups: readonly UserGroupRecord[] }) {
  const t = useT('app');
  const audience = member<{ userGroups: string[]; workstations: string[] }>(props.parts, 'audience') ?? {
    userGroups: [],
    workstations: [],
  };
  return (
    <div className="flex flex-col gap-1" data-testid="audience">
      <GroupsPick
        legend={t('config.alarms.audience.groups')}
        groups={props.groups}
        value={audience.userGroups}
        disabled={props.parts.readOnly}
        onChange={(userGroups) => {
          setDocumentMember(props.parts, 'audience', { ...audience, userGroups });
        }}
      />
      <p className="text-xs text-wp-text-muted">{t('config.alarms.audience.everyone')}</p>
    </div>
  );
}

/** The procedure the rule's alarms follow. */
export function ProcedurePicker(props: {
  parts: EditorParts;
  procedures: readonly ProcedureRecord[];
  pointer?: string;
}) {
  const t = useT('app');
  const text = useNameText();
  const key = (props.pointer ?? '/procedure').slice(1);
  return (
    <AlarmField label={t('config.alarms.procedure')} pointer={props.pointer ?? '/procedure'} parts={props.parts}>
      {(id) => (
        <select
          id={id}
          className={fieldClass}
          disabled={props.parts.readOnly}
          value={member<string>(props.parts, key) ?? ''}
          onChange={(event) => {
            setDocumentMember(props.parts, key, event.target.value === '' ? null : event.target.value);
          }}
        >
          <option value="">{t('config.alarms.noProcedure')}</option>
          {props.procedures.map((procedure) => (
            <option key={procedure.id} value={procedure.id}>
              {text(procedure.name)}
            </option>
          ))}
        </select>
      )}
    </AlarmField>
  );
}
