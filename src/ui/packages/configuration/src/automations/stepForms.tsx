import type { ExpressionEnvironment } from '@watchpoint/expressions';
import { useT } from '@watchpoint/i18n';
import { SchemaForm, type JSONSchema, type JSONSchemaProperty } from '@watchpoint/ui';
import { useMemo, useState } from 'react';
import type { RuleScope } from '../alarms/alarmApi.ts';
import { DurationField } from '../alarms/alarmFields.tsx';
import { CelEditor } from '../alarms/CelEditor.tsx';
import { useExpressionText } from '../alarms/queries.ts';
import { DevicePick, ScopeBuilder } from '../alarms/ScopeBuilder.tsx';
import { FieldProblems, type EditorParts } from '../forms/ObjectEditor.tsx';
import { RecipientsField } from '../notifications/recipients.tsx';
import { useCodeText } from '../shared/problems.ts';
import { deviceTriggers, type AutomationDocument, type EditableStep } from './automationTypes.ts';
import type { StepNode } from './flow.ts';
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
import { useCommands, type CommandInfo } from './queries.ts';

export interface StepFormProps {
  step: StepNode;
  /** Where the step stands in the document. */
  pointer: string;
  parts: EditorParts;
  document: AutomationDocument;
  env: ExpressionEnvironment;
  onChange(step: StepNode): void;
}

const triggerDevice = '{{trigger.device}}';
const triggerPlace = '{{trigger.location}}';

const hasTriggerDevice = (document: AutomationDocument) => {
  const trigger = document['trigger'];
  return isMembers(trigger) && deviceTriggers.includes(textOf(trigger['kind']));
};

/** A new step with what it needs to be understood; what only a person can say is empty. */
export function newStep(type: EditableStep, id: string, document: AutomationDocument): StepNode {
  switch (type) {
    case 'command':
      // Never all devices because nobody chose: the one that started it, or one still to be chosen.
      return {
        id,
        type,
        target: { deviceId: hasTriggerDevice(document) ? triggerDevice : '' },
        command: '',
        await: 'completed',
      };
    case 'raiseAlarm':
      return { id, type, text: '', priority: 300 };
    case 'notify':
      return { id, type, recipients: {}, subject: '', text: '' };
    case 'if':
      return { id, type, condition: '' };
    case 'wait':
      return { id, type, duration: 'PT10S' };
    case 'setVariable':
      return { id, type, variable: '', value: '' };
    case 'end':
      return { id, type, status: 'succeeded' };
  }
}

/** The fields each form shows with their problems; a problem anywhere else in the step is shown above the form. */
export const shownFields: Readonly<Record<EditableStep, readonly string[]>> = {
  command: ['target', 'command', 'arguments', 'await', 'timeout', 'reason', 'onFailure'],
  raiseAlarm: ['text', 'priority', 'deviceId', 'onFailure'],
  notify: ['recipients', 'channels', 'subject', 'text', 'priority', 'onFailure'],
  if: ['condition'],
  wait: ['duration'],
  setVariable: ['variable', 'value'],
  end: ['status', 'message'],
};

/** The words of a list as options, with their texts under `config.automations.<key>`. */
function useWords() {
  const t = useT('app');
  return (key: string, words: readonly string[]) =>
    words.map((value) => ({ value, label: t(`config.automations.${key}.${value}`) }));
}

/** What happens after the step failed; without a choice, what the automation says. */
function OnFailure(props: StepFormProps & { set(name: string, value: unknown): void }) {
  const t = useT('app');
  const words = useWords();
  return (
    <ChoicePart
      label={t('config.automations.steps.onFailure')}
      pointer={`${props.pointer}/onFailure`}
      parts={props.parts}
      value={props.step['onFailure']}
      empty={t('config.automations.steps.asAutomation')}
      options={words('steps.onFailures', ['stop', 'continue'])}
      onChange={(value) => {
        props.set('onFailure', value);
      }}
    />
  );
}

function PlaceholderHint(props: { document: AutomationDocument }) {
  const t = useT('app');
  return (
    <p className="text-xs text-wp-text-muted">
      {t('config.automations.placeholders')}{' '}
      <code dir="ltr">{hasTriggerDevice(props.document) ? '{{trigger.deviceName}}' : '{{trigger.time}}'}</code>
    </p>
  );
}

type TargetKind = 'trigger' | 'device' | 'selector';

/** The devices a command goes to: the one that started the automation, one device, or all that fit a choice. */
function TargetForm(props: StepFormProps & { set(name: string, value: unknown): void }) {
  const t = useT('app');
  const words = useWords();
  const codeText = useCodeText();
  const target = isMembers(props.step['target']) ? props.step['target'] : {};
  const deviceId = target['deviceId'];
  const kind: TargetKind = deviceId === undefined ? 'selector' : deviceId === triggerDevice ? 'trigger' : 'device';
  const selector = isMembers(target['selector']) ? (target['selector'] as RuleScope) : {};
  const places = selector.locationsSubtree ?? [];
  const pointer = `${props.pointer}/target`;
  const fromDevice = hasTriggerDevice(props.document);
  // Said at once, not only when it is saved: a choice that names nothing is not "all".
  const missing =
    kind === 'selector' && Object.keys(selector).length === 0
      ? [codeText('aut.target.unlimited')]
      : kind === 'device' && textOf(deviceId) === ''
        ? [t('config.automations.steps.chooseDevice')]
        : [];
  return (
    <div className="flex flex-col gap-2">
      <ChoicePart
        label={t('config.automations.steps.target')}
        pointer={pointer}
        parts={missing.length === 0 ? props.parts : { ...props.parts, messagesUnder: () => [] }}
        value={kind}
        options={words('steps.targets', [
          ...(fromDevice || kind === 'trigger' ? ['trigger'] : []),
          'device',
          'selector',
        ])}
        onChange={(next) => {
          props.set(
            'target',
            next === 'trigger' ? { deviceId: triggerDevice } : next === 'device' ? { deviceId: '' } : { selector: {} },
          );
        }}
      />
      {kind === 'device' ? (
        <DevicePick
          value={textOf(deviceId) === '' ? [] : [textOf(deviceId)]}
          onChange={(ids) => {
            props.set('target', { ...target, deviceId: ids.at(-1) ?? '' });
          }}
        />
      ) : null}
      {kind === 'selector' ? (
        <>
          {fromDevice || places.includes(triggerPlace) ? (
            <label className="flex items-center gap-2 text-sm">
              <input
                type="checkbox"
                checked={places.includes(triggerPlace)}
                onChange={(event) => {
                  const next = event.target.checked
                    ? [...places, triggerPlace]
                    : places.filter((place) => place !== triggerPlace);
                  props.set('target', {
                    ...target,
                    selector: withMember(selector as Members, 'locationsSubtree', next.length === 0 ? undefined : next),
                  });
                }}
              />
              {t('config.automations.steps.triggerPlace')}
            </label>
          ) : null}
          <ScopeBuilder
            devicesOnly
            value={selector}
            onChange={(scope) => {
              props.set('target', { ...target, selector: scope });
            }}
          />
        </>
      ) : null}
      <FieldProblems messages={missing} />
    </div>
  );
}

const plainTypes = new Set(['string', 'number', 'integer', 'boolean']);

/** The arguments of a command: by its parameters, or as text where a value comes from a placeholder. */
function ArgumentsForm(props: StepFormProps & { command: CommandInfo; set(name: string, value: unknown): void }) {
  const t = useT('app');
  const text = useExpressionText();
  const given = isMembers(props.step['arguments']) ? props.step['arguments'] : {};
  const [asText, setAsText] = useState(() => Object.values(given).some((value) => textOf(value).includes('{{')));
  const { command } = props;
  const typeOf = (name: string) => textOf(command.properties[name]?.['type']);
  const schema = useMemo<JSONSchema>(() => {
    const [capability, member] = command.path.split('.');
    return {
      type: 'object',
      properties: Object.fromEntries(
        Object.entries(command.properties).map(([name, raw]) => {
          const type = textOf(raw['type']);
          const key = `types:capabilities.${capability ?? ''}.commands.${member ?? ''}.parameters.${name}.name`;
          const title = text(key);
          const own = {
            type: asText || !plainTypes.has(type) ? 'string' : type,
            title: title === key || title.startsWith('⟦') || title.endsWith(`${name}.name`) ? name : title,
          } as JSONSchemaProperty;
          return [name, asText ? own : { ...(raw as JSONSchemaProperty), ...own }];
        }),
      ),
      ...(command.required.length === 0 ? {} : { required: command.required }),
    };
  }, [command, text, asText]);
  if (Object.keys(command.properties).length === 0) {
    return null;
  }
  /** What was typed as text, in the type of the parameter; a placeholder and what does not fit stay text. */
  const read = (name: string, value: unknown) => {
    if (typeof value !== 'string') {
      return value;
    }
    const type = typeOf(name);
    return type === 'boolean' && (value === 'true' || value === 'false')
      ? value === 'true'
      : (type === 'integer' || type === 'number') && value.trim() !== '' && Number.isFinite(Number(value))
        ? Number(value)
        : value;
  };
  return (
    <fieldset className="flex flex-col gap-2 text-sm">
      <legend className="font-medium">{t('config.automations.steps.arguments')}</legend>
      <label className="flex items-center gap-2">
        <input
          type="checkbox"
          checked={asText}
          onChange={(event) => {
            setAsText(event.target.checked);
          }}
        />
        {t('config.automations.steps.argumentsAsText')}
      </label>
      <SchemaForm
        schema={schema}
        values={
          asText
            ? Object.fromEntries(
                Object.entries(given).map(([name, value]) => [
                  name,
                  typeof value === 'string' ? value : JSON.stringify(value),
                ]),
              )
            : given
        }
        onChange={(values) => {
          const next = Object.fromEntries(
            Object.entries(values)
              .filter(([, value]) => value !== undefined && value !== '')
              .map(([name, value]) => [name, name in command.properties ? read(name, value) : given[name]]),
          );
          props.set('arguments', Object.keys(next).length === 0 ? undefined : next);
        }}
      />
      <FieldProblems messages={props.parts.messagesUnder(`${props.pointer}/arguments`)} />
    </fieldset>
  );
}

/** The translated name of a command (`doorMode.setMode` → "Set mode"), its path without a text. */
export function commandText(t: (key: string) => string, path: string): string {
  const [capability, member] = path.split('.');
  const key = `types:capabilities.${capability ?? ''}.commands.${member ?? ''}.name`;
  const text = t(key);
  return text === '' || text === key || text.startsWith('⟦') || text.endsWith('.name') ? path : text;
}

function CommandStep(props: StepFormProps & { set(name: string, value: unknown): void }) {
  const t = useT('app');
  const text = useExpressionText();
  const words = useWords();
  const commands = useCommands();
  const { step, pointer, parts, set } = props;
  const chosen = commands.find((command) => command.path === step['command']);
  return (
    <>
      <TargetForm {...props} />
      <ChoicePart
        label={t('config.automations.steps.command')}
        pointer={`${pointer}/command`}
        parts={parts}
        value={step['command']}
        empty={t('config.registry.links.pick')}
        options={commands.map(({ path }) => {
          const name = commandText(text, path);
          return { value: path, label: name === path ? path : `${name} (${path})` };
        })}
        onChange={(command) => {
          // The arguments are those of the command.
          props.onChange({ ...withMember(step, 'arguments', undefined), id: step.id, type: step.type, command });
        }}
      />
      {chosen === undefined ? (
        step['arguments'] === undefined ? null : (
          <KeptAsItIs value={step['arguments']} />
        )
      ) : (
        <ArgumentsForm key={chosen.path} {...props} command={chosen} />
      )}
      <ChoicePart
        label={t('config.automations.steps.await')}
        pointer={`${pointer}/await`}
        parts={parts}
        value={step['await'] ?? 'completed'}
        options={words('steps.awaits', ['accepted', 'completed', 'verified'])}
        onChange={(value) => {
          set('await', value);
        }}
      />
      <DurationField
        label={t('config.automations.steps.timeout')}
        value={textOf(step['timeout']) === '' ? undefined : textOf(step['timeout'])}
        optional
        maxSeconds={3600}
        messages={parts.messagesUnder(`${pointer}/timeout`)}
        onChange={(value) => {
          set('timeout', value);
        }}
      />
      <TextPart
        label={t('config.automations.steps.reason')}
        pointer={`${pointer}/reason`}
        parts={parts}
        value={step['reason']}
        hint={t('config.automations.steps.reasonHint')}
        onChange={(value) => {
          set('reason', value);
        }}
      />
      <OnFailure {...props} />
    </>
  );
}

const recipientLists = { user: 'users', group: 'groups', contact: 'contacts', roster: 'rosters' } as const;

function NotifyStep(props: StepFormProps & { set(name: string, value: unknown): void }) {
  const t = useT('app');
  const words = useWords();
  const { step, pointer, parts, set } = props;
  const lists = isMembers(step['recipients']) ? step['recipients'] : {};
  const recipients = Object.entries(recipientLists).flatMap(([kind, list]) =>
    (Array.isArray(lists[list]) ? (lists[list] as unknown[]) : []).map((id) => ({ [kind]: id })),
  );
  return (
    <>
      <RecipientsField
        label={t('config.alarms.actions.fields.recipients')}
        testId="step-recipients"
        recipients={recipients}
        kinds={['group', 'user', 'contact', 'roster']}
        none={t('config.automations.steps.nobody')}
        max={100}
        onChange={(next) => {
          let changed = lists;
          for (const [kind, list] of Object.entries(recipientLists)) {
            const ids = next.flatMap((recipient) =>
              isMembers(recipient) && typeof recipient[kind] === 'string' ? [recipient[kind]] : [],
            );
            changed = withMember(changed, list, ids.length === 0 ? undefined : ids);
          }
          set('recipients', changed);
        }}
      />
      <FieldProblems messages={parts.messagesUnder(`${pointer}/recipients`)} />
      <WordsPart
        label={t('config.alarms.actions.fields.channels')}
        pointer={`${pointer}/channels`}
        parts={parts}
        value={step['channels']}
        options={['email', 'sms', 'webhook'].map((value) => ({
          value,
          label: t(`config.alarms.actions.channelNames.${value}`),
        }))}
        onChange={(channels) => {
          set('channels', channels.length === 0 ? undefined : channels);
        }}
      />
      <TextPart
        label={t('config.automations.steps.subject')}
        pointer={`${pointer}/subject`}
        parts={parts}
        value={step['subject']}
        onChange={(value) => {
          props.onChange({ ...step, subject: value });
        }}
      />
      <TextPart
        label={t('config.automations.steps.text')}
        pointer={`${pointer}/text`}
        parts={parts}
        value={step['text']}
        lines={3}
        onChange={(value) => {
          props.onChange({ ...step, text: value });
        }}
      />
      <PlaceholderHint document={props.document} />
      <ChoicePart
        label={t('config.automations.steps.urgency')}
        pointer={`${pointer}/priority`}
        parts={parts}
        value={step['priority'] ?? 'normal'}
        options={words('steps.urgencies', ['low', 'normal', 'high', 'critical'])}
        onChange={(value) => {
          set('priority', value);
        }}
      />
      <OnFailure {...props} />
    </>
  );
}

function RaiseAlarmStep(props: StepFormProps & { set(name: string, value: unknown): void }) {
  const t = useT('app');
  const { step, pointer, parts, set } = props;
  const device = textOf(step['deviceId']);
  const about = device === '' ? 'none' : device === triggerDevice ? 'trigger' : 'device';
  const [picking, setPicking] = useState(false);
  const shown = picking ? 'device' : about;
  const fromDevice = hasTriggerDevice(props.document);
  return (
    <>
      <TextPart
        label={t('config.automations.steps.alarmText')}
        pointer={`${pointer}/text`}
        parts={parts}
        value={step['text']}
        onChange={(value) => {
          props.onChange({ ...step, text: value });
        }}
      />
      <PlaceholderHint document={props.document} />
      <NumberPart
        label={t('config.alarms.general.priority')}
        pointer={`${pointer}/priority`}
        parts={parts}
        value={step['priority']}
        min={1}
        max={1000}
        onChange={(value) => {
          set('priority', value);
        }}
      />
      <ChoicePart
        label={t('config.automations.steps.about')}
        pointer={`${pointer}/deviceId`}
        parts={parts}
        value={shown}
        options={[
          { value: 'none', label: t('config.automations.steps.abouts.none') },
          ...(fromDevice || shown === 'trigger'
            ? [{ value: 'trigger', label: t('config.automations.steps.targets.trigger') }]
            : []),
          { value: 'device', label: t('config.automations.steps.targets.device') },
        ]}
        onChange={(next) => {
          setPicking(next === 'device');
          set('deviceId', next === 'trigger' ? triggerDevice : undefined);
        }}
      />
      {shown === 'device' ? (
        <DevicePick
          value={device === '' ? [] : [device]}
          onChange={(ids) => {
            set('deviceId', ids.at(-1));
          }}
        />
      ) : null}
      <OnFailure {...props} />
    </>
  );
}

/** The form of a step, by its type (AUT §9); a type without a form is shown as the document has it. */
export function StepForm(props: StepFormProps) {
  const t = useT('app');
  const words = useWords();
  const { step, pointer, parts, env, document } = props;
  const set = (name: string, value: unknown) => {
    props.onChange(withMember(step, name, value) as StepNode);
  };
  const expression = (name: string, label: string, expected: 'bool' | 'any') => (
    <div>
      <CelEditor
        label={label}
        value={textOf(step[name])}
        env={env}
        expected={expected}
        readOnly={parts.readOnly}
        testId={`step-${name}`}
        onChange={(value) => {
          props.onChange({ ...step, [name]: value });
        }}
      />
      <FieldProblems messages={parts.messagesUnder(`${pointer}/${name}`)} />
    </div>
  );
  switch (step.type) {
    case 'command':
      return <CommandStep {...props} set={set} />;
    case 'raiseAlarm':
      return <RaiseAlarmStep {...props} set={set} />;
    case 'notify':
      return <NotifyStep {...props} set={set} />;
    case 'if':
      return expression('condition', t('config.automations.steps.condition'), 'bool');
    case 'setVariable': {
      const variables = (Array.isArray(document['variables']) ? (document['variables'] as unknown[]) : [])
        .filter(isMembers)
        .map((variable) => textOf(variable['name']))
        .filter((name) => name !== '');
      return (
        <>
          <ChoicePart
            label={t('config.automations.steps.variable')}
            pointer={`${pointer}/variable`}
            parts={parts}
            value={step['variable']}
            empty={t('config.registry.links.pick')}
            options={variables.map((name) => ({ value: name, label: name }))}
            {...(variables.length === 0 ? { hint: t('config.automations.steps.noVariables') } : {})}
            onChange={(variable) => {
              props.onChange({ ...step, variable });
            }}
          />
          {expression('value', t('config.automations.steps.value'), 'any')}
        </>
      );
    }
    case 'wait':
      return (
        <DurationField
          label={t('config.automations.steps.duration')}
          value={textOf(step['duration'])}
          maxSeconds={7 * 24 * 3600}
          messages={parts.messagesUnder(`${pointer}/duration`)}
          onChange={(value) => {
            set('duration', value);
          }}
        />
      );
    case 'end':
      return (
        <>
          <ChoicePart
            label={t('config.automations.steps.status')}
            pointer={`${pointer}/status`}
            parts={parts}
            value={step['status'] ?? 'succeeded'}
            options={words('steps.statuses', ['succeeded', 'failed'])}
            onChange={(value) => {
              set('status', value);
            }}
          />
          <TextPart
            label={t('config.automations.steps.message')}
            pointer={`${pointer}/message`}
            parts={parts}
            value={step['message']}
            onChange={(value) => {
              set('message', value);
            }}
          />
          <PlaceholderHint document={document} />
        </>
      );
    default:
      return <KeptAsItIs value={step} />;
  }
}
