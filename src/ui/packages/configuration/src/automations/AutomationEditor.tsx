import { useT } from '@watchpoint/i18n';
import { useTabs } from '@watchpoint/operation';
import { Trash2 } from 'lucide-react';
import { useEffect, useMemo, useState } from 'react';
import { useParams } from 'react-router';
import type { RuleScope } from '../alarms/alarmApi.ts';
import { AlarmField, DurationField, EditorSection } from '../alarms/alarmFields.tsx';
import { CelEditor } from '../alarms/CelEditor.tsx';
import { useRuleRecords } from '../alarms/queries.ts';
import { member, setDocumentMember } from '../alarms/RuleSections.tsx';
import { MultiPick, ScopeBuilder } from '../alarms/ScopeBuilder.tsx';
import { KindsField } from '../alarms/TriggerEditor.tsx';
import { FieldProblems, ObjectEditor, type EditorParts } from '../forms/ObjectEditor.tsx';
import { CheckField, fieldClass, LocationSelect, NameField } from '../registry/fields.tsx';
import { useNameText } from '../registry/queries.ts';
import { buttonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import {
  automationObjectType,
  deviceTriggers,
  newAutomation,
  triggerKinds,
  valueTypes,
  type AutomationDocument,
} from './automationTypes.ts';
import {
  ChoicePart,
  isMembers,
  KeptAsItIs,
  NumberPart,
  TextPart,
  textOf,
  withMember,
  WordsPart,
  type Members,
} from './parts.tsx';
import { useAutomationModel, useIdentities } from './queries.ts';
import { PlaceholderText } from './PlaceholderText.tsx';
import { StepsSection } from './StepsSection.tsx';
import { TestPanel, type Tested } from './TestPanel.tsx';
import { marksOf } from './trial.ts';
import { same, useHistory } from './useHistory.ts';
import { CommandResultForm, MaintenanceForm, ScheduleForm, WebhookSecret } from './TriggerParts.tsx';

const has = (list: readonly string[], word: string) => list.includes(word);

/** The rules an alarm trigger listens to; only for who may see the alarm rules. */
function RulesPick(props: { value: string[]; onChange(value: string[]): void }) {
  const t = useT('app');
  const text = useNameText();
  const rules = useRuleRecords().data ?? [];
  const known = rules.map((rule) => ({ id: rule.id, label: text(rule.name) }));
  return (
    <MultiPick
      legend={t('config.automations.trigger.rules')}
      testId="trigger-rules"
      options={[
        ...known,
        ...props.value.filter((id) => !known.some((rule) => rule.id === id)).map((id) => ({ id, label: id })),
      ]}
      value={props.value}
      onChange={props.onChange}
    />
  );
}

/** Rows with a name and a type each: the parameters of a trigger, the variables of an automation. */
function NamedRows(props: {
  title: string;
  pointer: string;
  parts: EditorParts;
  rows: readonly unknown[];
  max: number;
  add: string;
  fresh: Members;
  onChange(rows: unknown[]): void;
  children(row: Members, pointer: string, change: (row: Members) => void): React.ReactNode;
}) {
  const t = useT('app');
  const { rows, parts, onChange } = props;
  return (
    <fieldset className="flex flex-col gap-2 text-sm">
      <legend className="font-medium">{props.title}</legend>
      {rows.map((given, index) => {
        const row = isMembers(given) ? given : {};
        const at = `${props.pointer}/${index}`;
        const change = (next: Members) => {
          onChange(rows.map((other, place) => (place === index ? next : other)));
        };
        return (
          // Rows have no id of their own; they are only added at the end and taken out.
          <div key={index} className="flex flex-wrap items-end gap-3" data-testid="named-row">
            <TextPart
              label={t('config.automations.rows.name')}
              pointer={`${at}/name`}
              parts={parts}
              ltr
              value={row['name']}
              onChange={(name) => {
                change({ ...row, name });
              }}
            />
            <ChoicePart
              label={t('config.automations.rows.type')}
              pointer={`${at}/type`}
              parts={parts}
              value={row['type']}
              options={valueTypes.map((value) => ({ value, label: t(`config.automations.rows.types.${value}`) }))}
              onChange={(type) => {
                change({ ...row, type, ...('initial' in row ? { initial: initialOf(type) } : {}) });
              }}
            />
            {props.children(row, at, change)}
            <button
              type="button"
              className={buttonClass}
              aria-label={t('config.automations.rows.remove', { name: textOf(row['name']) || String(index + 1) })}
              onClick={() => {
                onChange(rows.filter((_, place) => place !== index));
              }}
            >
              <Trash2 aria-hidden="true" className="size-4" />
            </button>
          </div>
        );
      })}
      <button
        type="button"
        className={`${buttonClass} self-start`}
        disabled={rows.length >= props.max}
        onClick={() => {
          onChange([...rows, props.fresh]);
        }}
      >
        {props.add}
      </button>
      <FieldProblems messages={parts.messagesAt(props.pointer)} />
    </fieldset>
  );
}

const initialOf = (type: string): unknown => (type === 'bool' ? false : type === 'string' ? '' : 0);

const rowsOf = (value: unknown): unknown[] => (Array.isArray(value) ? (value as unknown[]) : []);

/** The value a variable has at the start of a run, in the type of the variable. */
function InitialValue(props: { row: Members; pointer: string; parts: EditorParts; onChange(row: Members): void }) {
  const t = useT('app');
  const { row, pointer, parts } = props;
  const label = t('config.automations.rows.initial');
  const at = `${pointer}/initial`;
  const change = (initial: unknown) => {
    props.onChange({ ...row, initial });
  };
  if (row['type'] === 'bool') {
    return (
      <ChoicePart
        label={label}
        pointer={at}
        parts={parts}
        value={String(row['initial'])}
        options={[
          { value: 'true', label: t('config.alarms.trigger.yes') },
          { value: 'false', label: t('config.alarms.trigger.no') },
        ]}
        onChange={(value) => {
          change(value === 'true');
        }}
      />
    );
  }
  if (row['type'] === 'string') {
    return <TextPart label={label} pointer={at} parts={parts} value={row['initial']} onChange={change} />;
  }
  return (
    <NumberPart
      label={label}
      pointer={at}
      parts={parts}
      value={row['initial']}
      whole={row['type'] === 'int'}
      onChange={(value) => {
        change(value ?? null);
      }}
    />
  );
}

/** What starts the automation (AUT §4.1). */
function TriggerForm(props: { parts: EditorParts; document: AutomationDocument }) {
  const t = useT('app');
  const { parts, document } = props;
  const model = useAutomationModel(document);
  const mayRules = usePermission('config.alarms.view').allowed;
  const trigger = isMembers(document['trigger']) ? document['trigger'] : {};
  const kind = textOf(trigger['kind']);
  const change = (next: Members) => {
    setDocumentMember(parts, 'trigger', next);
  };
  const set = (name: string, value: unknown) => {
    change(withMember(trigger, name, value));
  };
  const scope = isMembers(trigger['scope']) ? (trigger['scope'] as RuleScope) : {};
  const part = { parts, document, trigger, change, set };
  return (
    <>
      <ChoicePart
        label={t('config.automations.trigger.kind')}
        pointer="/trigger/kind"
        parts={parts}
        value={kind}
        options={triggerKinds.map((value) => ({ value, label: t(`config.automations.trigger.kinds.${value}`) }))}
        onChange={(next) => {
          change(newTrigger(next, scope));
        }}
      />
      {has(triggerKinds, kind) ? (
        <p className="text-xs text-wp-text-muted">{t(`config.automations.trigger.hints.${kind}`)}</p>
      ) : null}
      {kind === 'event' ? (
        <>
          <KindsField
            label={t('config.alarms.trigger.kindsLabel')}
            testId="trigger-events"
            value={rowsOf(trigger['events']) as string[]}
            known={model.events}
            onChange={(events) => {
              change({ ...trigger, events });
            }}
          />
          <FieldProblems messages={parts.messagesUnder('/trigger/events')} />
        </>
      ) : null}
      {kind === 'alarm' ? (
        <>
          <WordsPart
            label={t('config.automations.trigger.transitions')}
            pointer="/trigger/transitions"
            parts={parts}
            value={trigger['transitions']}
            options={['raised', 'acknowledged', 'resolved', 'closed', 'escalated'].map((value) => ({
              value,
              label: t(`config.alarms.actions.ons.${value}`),
            }))}
            onChange={(transitions) => {
              change({ ...trigger, transitions });
            }}
          />
          {mayRules ? (
            <RulesPick
              value={rowsOf(trigger['rules']) as string[]}
              onChange={(rules) => {
                set('rules', rules.length === 0 ? undefined : rules);
              }}
            />
          ) : null}
          <FieldProblems messages={parts.messagesUnder('/trigger/rules')} />
          <div className="flex flex-wrap gap-4">
            {(['minPriority', 'maxPriority'] as const).map((name) => (
              <NumberPart
                key={name}
                label={t(`config.automations.trigger.${name}`)}
                pointer={`/trigger/${name}`}
                parts={parts}
                value={trigger[name]}
                min={1}
                max={1000}
                placeholder={name === 'minPriority' ? '1' : '1000'}
                onChange={(value) => {
                  set(name, value);
                }}
              />
            ))}
          </div>
        </>
      ) : null}
      {kind === 'commandResult' ? <CommandResultForm {...part} /> : null}
      {kind === 'schedule' ? <ScheduleForm {...part} /> : null}
      {kind === 'maintenance' ? <MaintenanceForm {...part} /> : null}
      {deviceTriggers.includes(kind) ? (
        <>
          <ScopeBuilder
            devicesOnly
            value={scope}
            onChange={(next) => {
              // These two need no scope: an alarm trigger then also takes alarms of the system, which have no device.
              set('scope', has(['alarm', 'commandResult'], kind) && Object.keys(next).length === 0 ? undefined : next);
            }}
          />
          <FieldProblems messages={parts.messagesUnder('/trigger/scope')} />
          <CelEditor
            label={t(
              kind === 'property' ? 'config.automations.trigger.becomes' : 'config.automations.trigger.condition',
            )}
            value={textOf(trigger['condition'])}
            env={model.env}
            expected="bool"
            readOnly={parts.readOnly}
            testId="trigger-condition"
            onChange={(condition) => {
              if (kind === 'property') {
                change({ ...trigger, condition });
              } else {
                set('condition', condition.trim());
              }
            }}
          />
          <FieldProblems messages={parts.messagesUnder('/trigger/condition')} />
        </>
      ) : null}
      {has(['manual', 'called', 'webhook'], kind) ? (
        <NamedRows
          title={t(`config.automations.trigger.${kind === 'webhook' ? 'fields' : 'parameters'}`)}
          pointer="/trigger/parameters"
          parts={parts}
          rows={rowsOf(trigger['parameters'])}
          max={20}
          add={t('config.automations.trigger.addParameter')}
          fresh={{ name: '', type: 'string', required: true }}
          onChange={(rows) => {
            set('parameters', rows.length === 0 ? undefined : rows);
          }}
        >
          {(row, _at, changeRow) => (
            <label className="flex items-center gap-2 pb-1">
              <input
                type="checkbox"
                checked={row['required'] === true}
                onChange={(event) => {
                  changeRow({ ...row, required: event.target.checked });
                }}
              />
              {t('config.automations.trigger.required')}
            </label>
          )}
        </NamedRows>
      ) : null}
      {kind === 'webhook' ? <WebhookSecret /> : null}
      {has(triggerKinds, kind) ? (
        <FieldProblems messages={parts.messagesAt('/trigger')} />
      ) : (
        <>
          <KeptAsItIs value={trigger} />
          <FieldProblems messages={parts.messagesUnder('/trigger')} />
        </>
      )}
    </>
  );
}

/** A trigger of another kind; the choice of devices stays, where the new kind has one. */
export function newTrigger(kind: string, scope: RuleScope): Members {
  switch (kind) {
    case 'event':
      return { kind, events: [], scope };
    case 'property':
      return { kind, scope, condition: '' };
    case 'alarm':
      return { kind, transitions: ['raised'], ...(Object.keys(scope).length === 0 ? {} : { scope }) };
    case 'commandResult':
      return { kind, commands: [], outcomes: ['succeeded'], ...(Object.keys(scope).length === 0 ? {} : { scope }) };
    case 'schedule':
      return { kind, when: 'cron', cron: '0 8 * * *' };
    case 'maintenance':
      return { kind, changes: ['started'] };
    default:
      return { kind };
  }
}

/** The script user whose rights count, and the sentence that says so. */
function IdentityForm(props: { parts: EditorParts }) {
  const t = useT('app');
  const { parts } = props;
  const identities = useIdentities();
  const chosen = parts.value['identity'];
  // One that may not be chosen any more (a user of Watchpoint itself, a deleted one) stays, and is said to be so.
  const other =
    typeof chosen === 'string' && identities.data !== undefined && !identities.data.some((x) => x.id === chosen)
      ? [{ value: chosen, label: t('config.automations.identity.other') }]
      : [];
  return (
    <>
      <p className="text-sm">{t('config.automations.identity.hint')}</p>
      <ChoicePart
        label={t('config.automations.identity.user')}
        pointer="/identity"
        parts={parts}
        value={parts.value['identity']}
        empty={t('config.registry.links.pick')}
        options={[
          ...other,
          ...(identities.data ?? []).map((identity) => ({
            value: identity.id,
            label: identity.usable ? identity.name : t('config.automations.identity.unusable', { name: identity.name }),
          })),
        ]}
        onChange={(identity) => {
          setDocumentMember(parts, 'identity', identity === '' ? undefined : identity);
        }}
      />
    </>
  );
}

/** What happens when it starts again while it runs, and the limits of a run. */
function RunningForm(props: { parts: EditorParts }) {
  const t = useT('app');
  const { parts } = props;
  const concurrency = isMembers(parts.value['concurrency']) ? parts.value['concurrency'] : {};
  const limits = isMembers(parts.value['limits']) ? parts.value['limits'] : {};
  const setConcurrency = (next: Members) => {
    setDocumentMember(parts, 'concurrency', next);
  };
  const setLimit = (name: string, value: unknown) => {
    const next = withMember(limits, name, value);
    setDocumentMember(parts, 'limits', Object.keys(next).length === 0 ? undefined : next);
  };
  return (
    <>
      <ChoicePart
        label={t('config.automations.running.policy')}
        pointer="/concurrency/policy"
        parts={parts}
        value={concurrency['policy']}
        options={['skipIfRunning', 'queue', 'replace', 'parallel'].map((value) => ({
          value,
          label: t(`config.automations.running.policies.${value}`),
        }))}
        onChange={(policy) => {
          setConcurrency({ ...withMember(concurrency, 'maxParallel', undefined), policy });
        }}
      />
      {concurrency['policy'] === 'parallel' ? (
        <NumberPart
          label={t('config.automations.running.maxParallel')}
          pointer="/concurrency/maxParallel"
          parts={parts}
          value={concurrency['maxParallel']}
          min={1}
          max={20}
          placeholder="20"
          onChange={(value) => {
            setConcurrency(withMember(concurrency, 'maxParallel', value));
          }}
        />
      ) : null}
      <PlaceholderText
        document={parts.value}
        label={t('config.automations.running.key')}
        pointer="/concurrency/key"
        parts={parts}
        ltr
        value={concurrency['key']}
        hint={t('config.automations.running.keyHint')}
        onChange={(value) => {
          setConcurrency(withMember(concurrency, 'key', value));
        }}
      />
      <FieldProblems messages={parts.messagesAt('/concurrency')} />
      <ChoicePart
        label={t('config.automations.running.failure')}
        pointer="/failurePolicy"
        parts={parts}
        value={parts.value['failurePolicy'] ?? 'stop'}
        options={['stop', 'continue'].map((value) => ({
          value,
          label: t(`config.automations.steps.onFailures.${value}`),
        }))}
        onChange={(value) => {
          setDocumentMember(parts, 'failurePolicy', value);
        }}
      />
      <fieldset className="flex flex-col gap-2">
        <legend className="text-sm font-medium">{t('config.automations.running.limits')}</legend>
        <p className="text-xs text-wp-text-muted">{t('config.automations.running.limitsHint')}</p>
        <div className="flex flex-wrap gap-4">
          <DurationField
            label={t('config.automations.running.maxDuration')}
            value={textOf(limits['maxDuration']) === '' ? undefined : textOf(limits['maxDuration'])}
            optional
            maxSeconds={7 * 24 * 3600}
            messages={parts.messagesUnder('/limits/maxDuration')}
            onChange={(value) => {
              setLimit('maxDuration', value);
            }}
          />
          <DurationField
            label={t('config.automations.running.maxStartAge')}
            value={textOf(limits['maxStartAge']) === '' ? undefined : textOf(limits['maxStartAge'])}
            optional
            messages={parts.messagesUnder('/limits/maxStartAge')}
            onChange={(value) => {
              setLimit('maxStartAge', value);
            }}
          />
          <NumberPart
            label={t('config.automations.running.maxSteps')}
            pointer="/limits/maxSteps"
            parts={parts}
            value={limits['maxSteps']}
            min={1}
            max={10_000}
            placeholder="500"
            onChange={(value) => {
              setLimit('maxSteps', value);
            }}
          />
          <NumberPart
            label={t('config.automations.running.maxStartsPerMinute')}
            pointer="/limits/maxStartsPerMinute"
            parts={parts}
            value={limits['maxStartsPerMinute']}
            min={1}
            max={600}
            placeholder="60"
            onChange={(value) => {
              setLimit('maxStartsPerMinute', value);
            }}
          />
        </div>
      </fieldset>
    </>
  );
}

function AutomationForm(props: { id: string; parts: EditorParts; isNew: boolean }) {
  const t = useT('app');
  const history = useHistory(props.parts.value, props.parts.setValue);
  // Every change of this form can be undone.
  const parts: EditorParts = { ...props.parts, setValue: history.change };
  const document = parts.value;
  const { env } = useAutomationModel(document);
  const mayTest = usePermission('config.automations.edit').allowed;
  const [tested, setTested] = useState<Tested | undefined>(undefined);
  // A save gives the same document back as another object.
  const outdated = tested !== undefined && !same(tested.document, document);
  const marks = useMemo(
    () => (outdated || tested?.answer.run == null ? undefined : marksOf(tested.answer.run)),
    [outdated, tested],
  );

  // A new automation starts from a complete document that the user fills in.
  const empty = Object.keys(document).length === 0;
  useEffect(() => {
    if (props.isNew && empty) {
      props.parts.setValue(newAutomation());
    }
    // Only an empty new document is filled.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [props.isNew, empty]);
  if (empty) {
    return null;
  }

  return (
    <div className="flex flex-col gap-4">
      <EditorSection title={t('config.alarms.sections.general')} testId="automation-general">
        <AlarmField label={t('config.alarms.general.key')} pointer="/key" parts={parts}>
          {(id) => (
            <input
              id={id}
              dir="ltr"
              className={fieldClass}
              value={member<string>(parts, 'key') ?? ''}
              onChange={(event) => {
                setDocumentMember(parts, 'key', event.target.value);
              }}
            />
          )}
        </AlarmField>
        <NameField parts={parts} label={t('config.alarms.general.name')} />
        <CheckField parts={parts} name="enabled" label={t('config.automations.general.enabled')} fallback />
        <CheckField parts={parts} name="safety" label={t('config.automations.general.safety')} fallback={false} />
        <FieldProblems messages={[...parts.messagesAt('/enabled'), ...parts.messagesAt('/safety')]} />
        <AlarmField label={t('config.automations.general.location')} pointer="/location" parts={parts}>
          {(id) => (
            <LocationSelect
              id={id}
              value={member<string>(parts, 'location')}
              empty={t('config.automations.general.site')}
              onChange={(location) => {
                setDocumentMember(parts, 'location', location);
              }}
            />
          )}
        </AlarmField>
        <p className="text-xs text-wp-text-muted">{t('config.automations.general.locationHint')}</p>
      </EditorSection>
      <EditorSection title={t('config.automations.sections.identity')} testId="automation-identity">
        <IdentityForm parts={parts} />
      </EditorSection>
      <EditorSection title={t('config.automations.sections.trigger')} testId="automation-trigger">
        <TriggerForm parts={parts} document={document} />
      </EditorSection>
      <EditorSection title={t('config.automations.sections.variables')} testId="automation-variables">
        <NamedRows
          title={t('config.automations.sections.variables')}
          pointer="/variables"
          parts={parts}
          rows={rowsOf(document['variables'])}
          max={50}
          add={t('config.automations.rows.addVariable')}
          fresh={{ name: '', type: 'string', initial: '' }}
          onChange={(rows) => {
            setDocumentMember(parts, 'variables', rows);
          }}
        >
          {(row, at, changeRow) => <InitialValue row={row} pointer={at} parts={parts} onChange={changeRow} />}
        </NamedRows>
      </EditorSection>
      <EditorSection title={t('config.automations.sections.steps')} testId="automation-steps">
        <FieldProblems messages={[...parts.messagesAt('/nodes'), ...parts.messagesUnder('/edges')]} />
        <StepsSection
          history={history}
          marks={marks}
          flow={document}
          pointer=""
          parts={parts}
          document={document}
          env={env}
          onChange={(next) => {
            parts.setValue(next);
          }}
        />
      </EditorSection>
      <EditorSection title={t('config.automations.sections.running')} testId="automation-running">
        <RunningForm parts={parts} />
      </EditorSection>
      {mayTest ? (
        <EditorSection title={t('config.automations.sections.test')} testId="automation-test">
          <TestPanel id={props.id} document={document} tested={tested} outdated={outdated} onTested={setTested} />
        </EditorSection>
      ) : null}
    </div>
  );
}

/**
 * `/config/automations/:id` (AUT §9): what starts the automation, whose rights its steps use, and the steps as a list.
 * What the editor does not know stays in the document word for word. `?new=1` creates, switched off.
 */
export function AutomationEditor() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const { currentPath } = useTabs();
  const isNew = new URLSearchParams(currentPath.split('?')[1] ?? '').get('new') === '1';
  const canEdit = usePermission('config.automations.edit').allowed;
  return (
    <ObjectEditor
      objectType={automationObjectType}
      id={id}
      title={t('config.automations.type')}
      isNew={isNew}
      readOnly={!canEdit}
    >
      {(parts) => <AutomationForm id={id} parts={parts} isNew={isNew} />}
    </ObjectEditor>
  );
}
