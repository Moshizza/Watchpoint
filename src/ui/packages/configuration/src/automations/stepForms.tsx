import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import type { RuleScope } from '../alarms/alarmApi.ts';
import { DurationField } from '../alarms/alarmFields.tsx';
import { CelEditor } from '../alarms/CelEditor.tsx';
import { useExpressionText } from '../alarms/queries.ts';
import { DevicePick, ScopeBuilder } from '../alarms/ScopeBuilder.tsx';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { useCodeText } from '../shared/problems.ts';
import type { AutomationDocument, EditableStep } from './automationTypes.ts';
import type { StepNode } from './flow.ts';
import { BookmarkStep, ShowOnScreensStep, SnapshotStep } from './cameraSteps.tsx';
import { AlarmStep, AskStep, CasesForm, ParallelForm, StartStep } from './moreSteps.tsx';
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
import { hasTriggerAlarm } from './placeholders.ts';
import { PlaceholderText } from './PlaceholderText.tsx';
import { useCommands, type CommandInfo } from './queries.ts';
import {
  hasTriggerDevice,
  OnFailure,
  PeopleLists,
  PlaceholderHint,
  triggerDevice,
  triggerPlace,
  useWords,
  ValuesForm,
  type SetStepProps,
  type StepFormProps,
} from './stepParts.tsx';

const newCameras = (document: AutomationDocument) =>
  hasTriggerDevice(document) ? { camerasOf: triggerDevice } : { cameras: [] };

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
    case 'updateAlarm':
      // No priority: who only adds a comment must not change it unseen.
      return { id, type, alarm: hasTriggerAlarm(document) ? '{{trigger.alarm}}' : '' };
    case 'comment':
      return { id, type, alarm: hasTriggerAlarm(document) ? '{{trigger.alarm}}' : '', text: '' };
    case 'closeAlarm':
      return { id, type, alarm: hasTriggerAlarm(document) ? '{{trigger.alarm}}' : '' };
    case 'askOperator':
      return { id, type, audience: {}, kind: 'confirm', text: { default: '' }, timeout: 'PT5M' };
    case 'showOnScreens':
      return { id, type, ...newCameras(document), to: {}, text: '', duration: 'PT5M' };
    case 'snapshot':
      return { id, type, ...newCameras(document) };
    case 'bookmark':
      return { id, type, ...newCameras(document), text: '' };
    case 'startAutomation':
      return { id, type, automationId: '', await: 'started' };
    case 'switch':
      return { id, type, value: '', cases: [{ branch: 'case1', equals: '' }] };
    case 'waitUntil':
      return { id, type, condition: '', timeout: 'PT1M' };
    case 'repeat':
      return { id, type, count: 2, body: { nodes: [], edges: [] } };
    case 'try':
      return { id, type, body: { nodes: [], edges: [] } };
    case 'parallel':
      return {
        id,
        type,
        join: 'all',
        branches: ['way1', 'way2'].map((name) => ({ name, nodes: [], edges: [] })),
      };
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
  updateAlarm: ['alarm', 'priority', 'comment', 'onFailure'],
  comment: ['alarm', 'text', 'onFailure'],
  closeAlarm: ['alarm', 'report', 'onFailure'],
  askOperator: ['audience', 'kind', 'text', 'options', 'timeout', 'default', 'onFailure'],
  showOnScreens: ['cameras', 'camerasOf', 'to', 'text', 'duration', 'onFailure'],
  snapshot: ['cameras', 'camerasOf', 'alarm', 'onFailure'],
  bookmark: ['cameras', 'camerasOf', 'text', 'onFailure'],
  startAutomation: ['automationId', 'parameters', 'await', 'timeout', 'onFailure'],
  switch: ['value', 'cases'],
  waitUntil: ['condition', 'timeout'],
  repeat: ['count'],
  parallel: ['join'],
  try: [],
};

type TargetKind = 'trigger' | 'device' | 'selector';

/** The devices a command goes to: the one that started the automation, one device, or all that fit a choice. */
function TargetForm(props: SetStepProps) {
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

/** The arguments of a command, by its parameters. */
function ArgumentsForm(props: SetStepProps & { command: CommandInfo }) {
  const t = useT('app');
  const text = useExpressionText();
  const { command } = props;
  const [capability = '', member = ''] = command.path.split('.');
  const known = (key: string) => {
    const found = text(`types:capabilities.${capability}.${key}`);
    return found === '' || found.startsWith('⟦') || found.endsWith(key) ? undefined : found;
  };
  return (
    <ValuesForm
      title={t('config.automations.steps.arguments')}
      member="arguments"
      form={props}
      values={isMembers(props.step['arguments']) ? props.step['arguments'] : {}}
      fields={Object.entries(command.properties).map(([name, schema]) => ({
        name,
        title: known(`commands.${member}.parameters.${name}.name`) ?? name,
        required: command.required.includes(name),
        schema,
        // A parameter is mostly named like the property it sets, and that one has texts for its values.
        valueText: (value) =>
          known(`commands.${member}.parameters.${name}.values.${value}`) ??
          known(`properties.${name}.values.${value}`) ??
          value,
      }))}
      onChange={(values) => {
        props.set('arguments', values);
      }}
    />
  );
}

/** What a new command starts with: the usual value of each parameter that must be there. */
function usualArguments(command: CommandInfo | undefined): Members | undefined {
  const usual = (command?.required ?? []).flatMap((name) => {
    const value = command?.properties[name]?.['default'];
    return value === undefined ? [] : [[name, value] as const];
  });
  return usual.length === 0 ? undefined : Object.fromEntries(usual);
}

/** The translated name of a command (`doorMode.setMode` → "Set mode"), its path without a text. */
export function commandText(t: (key: string) => string, path: string): string {
  const [capability, member] = path.split('.');
  const key = `types:capabilities.${capability ?? ''}.commands.${member ?? ''}.name`;
  const text = t(key);
  return text === '' || text === key || text.startsWith('⟦') || text.endsWith('.name') ? path : text;
}

function CommandStep(props: SetStepProps) {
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
          const usual = usualArguments(commands.find((candidate) => candidate.path === command));
          props.onChange({ ...withMember(step, 'arguments', usual), id: step.id, type: step.type, command });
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

const recipientLists = { group: 'groups', user: 'users', contact: 'contacts', roster: 'rosters' } as const;

function NotifyStep(props: SetStepProps) {
  const t = useT('app');
  const words = useWords();
  const { step, pointer, parts, set } = props;
  return (
    <>
      <PeopleLists
        label={t('config.alarms.actions.fields.recipients')}
        testId="step-recipients"
        lists={recipientLists}
        value={step['recipients']}
        none={t('config.automations.steps.nobody')}
        onChange={(recipients) => {
          set('recipients', recipients);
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
      <PlaceholderText
        document={props.document}
        step={step}
        label={t('config.automations.steps.subject')}
        pointer={`${pointer}/subject`}
        parts={parts}
        value={step['subject']}
        onChange={(value) => {
          props.onChange({ ...step, subject: value });
        }}
      />
      <PlaceholderText
        document={props.document}
        step={step}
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

function RaiseAlarmStep(props: SetStepProps) {
  const t = useT('app');
  const { step, pointer, parts, set } = props;
  const device = textOf(step['deviceId']);
  const about = device === '' ? 'none' : device === triggerDevice ? 'trigger' : 'device';
  const [picking, setPicking] = useState(false);
  const shown = picking ? 'device' : about;
  const fromDevice = hasTriggerDevice(props.document);
  return (
    <>
      <PlaceholderText
        document={props.document}
        step={step}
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
          <PlaceholderText
            document={props.document}
            step={step}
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
    case 'updateAlarm':
    case 'comment':
    case 'closeAlarm':
      return <AlarmStep {...props} set={set} />;
    case 'askOperator':
      return <AskStep {...props} set={set} />;
    case 'showOnScreens':
      return <ShowOnScreensStep {...props} set={set} />;
    case 'snapshot':
      return <SnapshotStep {...props} set={set} />;
    case 'bookmark':
      return <BookmarkStep {...props} set={set} />;
    case 'startAutomation':
      return <StartStep {...props} set={set} />;
    case 'switch':
      return (
        <>
          {expression('value', t('config.automations.steps.switchValue'), 'any')}
          <CasesForm {...props} />
        </>
      );
    case 'waitUntil':
      return (
        <>
          {expression('condition', t('config.automations.steps.condition'), 'bool')}
          <DurationField
            label={t('config.automations.steps.timeout')}
            value={textOf(step['timeout'])}
            maxSeconds={7 * 24 * 3600}
            messages={parts.messagesUnder(`${pointer}/timeout`)}
            onChange={(value) => {
              set('timeout', value);
            }}
          />
        </>
      );
    case 'repeat':
      return (
        <NumberPart
          label={t('config.automations.steps.count')}
          pointer={`${pointer}/count`}
          parts={parts}
          value={step['count']}
          min={1}
          max={100}
          onChange={(value) => {
            set('count', value);
          }}
        />
      );
    case 'try':
      return <p className="text-xs text-wp-text-muted">{t('config.automations.steps.tryHint')}</p>;
    case 'parallel':
      return <ParallelForm {...props} set={set} />;
    default:
      return <KeptAsItIs value={step} />;
  }
}
