import { useT } from '@watchpoint/i18n';
import { DurationField } from '../alarms/alarmFields.tsx';
import { DevicePick } from '../alarms/ScopeBuilder.tsx';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { WorkstationsPick } from '../shared/WorkstationsPick.tsx';
import type { StepNode } from './flow.ts';
import { ChoicePart, isMembers, textOf, withMember } from './parts.tsx';
import { alarmNames } from './placeholders.ts';
import { PlaceholderText } from './PlaceholderText.tsx';
import {
  hasTriggerDevice,
  OnFailure,
  PartProblems,
  PeopleLists,
  PlaceholderHint,
  triggerDevice,
  useWords,
  type SetStepProps,
} from './stepParts.tsx';

/** As many cameras as a step can have (AUT §7.9). */
const maxCameras = 4;
const audienceLists = { group: 'groups', user: 'users' } as const;
const listOf = (value: unknown): string[] =>
  Array.isArray(value) ? (value as unknown[]).filter((one): one is string => typeof one === 'string') : [];

type Which = 'trigger' | 'device' | 'named';

/** The cameras of a step: those that see the device that started it, those that see another device, or some by name. */
function CamerasForm(props: SetStepProps) {
  const t = useT('app');
  const words = useWords();
  const { step, pointer, parts } = props;
  const linked = textOf(step['camerasOf']);
  const which: Which = step['camerasOf'] === undefined ? 'named' : linked === triggerDevice ? 'trigger' : 'device';
  const cameras = listOf(step['cameras']);
  const put = (name: 'camerasOf' | 'cameras', value: unknown) => {
    // One of the two, never both.
    const rest = withMember(withMember(step, 'camerasOf', undefined), 'cameras', undefined);
    props.onChange({ ...rest, [name]: value } as StepNode);
  };
  const missing =
    which === 'named' && cameras.length === 0
      ? [t('config.automations.steps.chooseCamera')]
      : which === 'device' && linked === ''
        ? [t('config.automations.steps.chooseDevice')]
        : [];
  return (
    <div className="flex flex-col gap-2 text-sm">
      <ChoicePart
        label={t('config.automations.steps.cameras')}
        pointer={`${pointer}/${which === 'named' ? 'cameras' : 'camerasOf'}`}
        parts={missing.length === 0 ? parts : { ...parts, messagesUnder: () => [] }}
        value={which}
        options={words('steps.whichCameras', [
          ...(hasTriggerDevice(props.document) || which === 'trigger' ? ['trigger'] : []),
          'device',
          'named',
        ])}
        {...(which === 'named' ? {} : { hint: t('config.automations.steps.linkedHint', { max: maxCameras }) })}
        onChange={(next) => {
          put(
            next === 'named' ? 'cameras' : 'camerasOf',
            next === 'named' ? [] : next === 'trigger' ? triggerDevice : '',
          );
        }}
      />
      {which === 'named' ? (
        <DevicePick
          capability="video"
          label={t('config.automations.steps.cameraNames', { max: maxCameras })}
          value={cameras}
          onChange={(ids) => {
            // One more takes the place of the last one.
            put('cameras', ids.length > maxCameras ? [...ids.slice(0, maxCameras - 1), ids.at(-1)] : ids);
          }}
        />
      ) : which === 'device' ? (
        <DevicePick
          value={linked === '' ? [] : [linked]}
          label={t('config.automations.steps.cameraDevice')}
          onChange={(ids) => {
            put('camerasOf', ids.at(-1) ?? '');
          }}
        />
      ) : null}
      <FieldProblems messages={missing} />
    </div>
  );
}

/** Takes a picture with each camera, for the run and, if wanted, for an alarm (AUT §7.9). */
export function SnapshotStep(props: SetStepProps) {
  const t = useT('app');
  const { step, pointer, parts, set } = props;
  const names = alarmNames(props.document, step);
  return (
    <>
      <CamerasForm {...props} />
      {names.length === 0 && step['alarm'] === undefined ? null : (
        <ChoicePart
          label={t('config.automations.steps.pictureAlarm')}
          pointer={`${pointer}/alarm`}
          parts={parts}
          value={step['alarm']}
          empty={t('config.automations.steps.noPictureAlarm')}
          options={names.map((name) => ({
            value: `{{${name}}}`,
            label:
              name === 'trigger.alarm'
                ? t('config.automations.steps.alarms.trigger')
                : t('config.automations.steps.alarms.raised', { step: name.split('.')[1] ?? '' }),
          }))}
          onChange={(alarm) => {
            set('alarm', alarm);
          }}
        />
      )}
      <p className="text-sm text-wp-text-muted">{t('config.automations.steps.pictureHint')}</p>
      <OnFailure {...props} />
    </>
  );
}

/** Sets a bookmark in the recording of each camera. */
export function BookmarkStep(props: SetStepProps) {
  const t = useT('app');
  const { step, pointer, parts } = props;
  return (
    <>
      <CamerasForm {...props} />
      <PlaceholderText
        label={t('config.automations.steps.bookmarkText')}
        pointer={`${pointer}/text`}
        parts={parts}
        document={props.document}
        step={step}
        value={step['text']}
        onChange={(value) => {
          props.onChange({ ...step, text: value });
        }}
      />
      <PlaceholderHint document={props.document} />
      <OnFailure {...props} />
    </>
  );
}

/** Shows cameras beside the work of people for some time. */
export function ShowOnScreensStep(props: SetStepProps) {
  const t = useT('app');
  const { step, pointer, parts, set } = props;
  const audience = isMembers(step['to']) ? step['to'] : {};
  return (
    <>
      <CamerasForm {...props} />
      <PeopleLists
        label={t('config.automations.steps.showTo')}
        testId="step-show-to"
        lists={audienceLists}
        value={audience}
        none={t('config.automations.steps.nobodyShown')}
        onChange={(next) => {
          props.onChange({ ...step, to: next });
        }}
      />
      <WorkstationsPick
        legend={t('config.automations.steps.showAt')}
        testId="step-show-at"
        value={listOf(audience['workstations'])}
        onChange={(ids) => {
          props.onChange({ ...step, to: withMember(audience, 'workstations', ids.length === 0 ? undefined : ids) });
        }}
      />
      <PartProblems form={props} member="to" />
      <PlaceholderText
        label={t('config.automations.steps.showText')}
        pointer={`${pointer}/text`}
        parts={parts}
        document={props.document}
        step={step}
        value={step['text']}
        lines={2}
        onChange={(value) => {
          set('text', value);
        }}
      />
      <PlaceholderHint document={props.document} />
      <DurationField
        label={t('config.automations.steps.showFor')}
        value={textOf(step['duration']) === '' ? 'PT5M' : textOf(step['duration'])}
        maxSeconds={3600}
        messages={parts.messagesUnder(`${pointer}/duration`)}
        onChange={(value) => {
          set('duration', value);
        }}
      />
      <p className="text-sm text-wp-text-muted">{t('config.automations.steps.showHint')}</p>
      <OnFailure {...props} />
    </>
  );
}
