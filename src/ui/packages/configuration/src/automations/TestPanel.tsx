import { useMutation, useQuery } from '@tanstack/react-query';
import { formatDateTime, formatDuration, useCulture, useT } from '@watchpoint/i18n';
import { useErrorText, useEventTitle, useOperation, useReason, type JournalEventDto } from '@watchpoint/operation';
import { useId, useRef, useState } from 'react';
import { DurationField } from '../alarms/alarmFields.tsx';
import type { RuleScope } from '../alarms/alarmApi.ts';
import { DevicePick } from '../alarms/ScopeBuilder.tsx';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { useNameText } from '../registry/queries.ts';
import type { LocalizedName } from '../shared/configApi.ts';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { useCodeText } from '../shared/problems.ts';
import { deviceTriggers, type AutomationDocument } from './automationTypes.ts';
import { allSteps } from './flow.ts';
import { isMembers, textOf } from './parts.tsx';
import { useAutomationModel, useListedAutomations } from './queries.ts';
import { commandText } from './stepForms.tsx';
import { useStepType, useWayTitle } from './stepView.tsx';
import { useExpressionText } from '../alarms/queries.ts';
import {
  choicesAt,
  outcomeOf,
  startFields,
  triggerBody,
  type StartField,
  type TestAnswer,
  type TestEffect,
  type TestRun,
} from './trial.ts';

const days = 7;
const lasting = (seconds: number) => {
  const [d, h, m] = [Math.floor(seconds / 86_400), Math.floor(seconds / 3600) % 24, Math.floor(seconds / 60) % 60];
  return `P${String(d)}DT${String(h)}H${String(m)}M${String(seconds % 60)}S`;
};
const between = (from: string, to: string) => lasting(Math.round((Date.parse(to) - Date.parse(from)) / 1000));

/** The most events of the past offered to start with. */
const mostOffered = 50;

/** The events of the last days that could have started the automation; none without the right to see events. */
function usePastEvents(document: AutomationDocument) {
  const { api } = useOperation();
  const trigger = isMembers(document['trigger']) ? document['trigger'] : {};
  const kinds = trigger['kind'] === 'event' && Array.isArray(trigger['events']) ? (trigger['events'] as string[]) : [];
  const scope = (trigger['scope'] ?? {}) as RuleScope;
  const query = {
    kind: kinds.join(','),
    ...(scope.locationsSubtree == null || scope.locationsSubtree.length === 0
      ? {}
      : { location: scope.locationsSubtree.join(',') }),
    ...(scope.devices == null || scope.devices.length === 0 ? {} : { entity: scope.devices.join(',') }),
  };
  const events = useQuery({
    queryKey: ['automations', 'pastEvents', query],
    queryFn: async () => {
      const to = new Date();
      const range = { from: new Date(to.getTime() - days * 86_400_000).toISOString(), to: to.toISOString() };
      const parameters = new URLSearchParams({ ...query, ...range, limit: String(mostOffered) });
      return (await api.send<{ items: JournalEventDto[] }>('GET', `/api/v1/events?${parameters.toString()}`)).body
        .items;
    },
    enabled: kinds.length > 0,
    retry: false,
  });
  return kinds.length === 0 ? undefined : events;
}

/** One value of the start, by its type. */
function StartValue(props: {
  field: StartField;
  value: string;
  messages: readonly string[];
  onChange(value: string): void;
}) {
  const t = useT('app');
  const id = useId();
  const timeZone = useUserTimeZone();
  const { field, value, messages, onChange } = props;
  const name = field.name.startsWith('parameters.') ? field.name.slice('parameters.'.length) : field.name;
  const label = field.required === true ? `${name} *` : name;
  if (field.type === 'duration') {
    return (
      <DurationField
        label={label}
        value={value === '' ? undefined : value}
        optional
        messages={messages}
        onChange={(next) => {
          onChange(next ?? '');
        }}
      />
    );
  }
  const choices = field.type === 'bool' ? ['true', 'false'] : field.choices;
  return (
    <div className="flex flex-col gap-1 text-sm">
      <label htmlFor={id} className="font-medium">
        <bdi>{label}</bdi>
      </label>
      {choices === undefined ? (
        <input
          id={id}
          className={fieldClass}
          type={field.type === 'string' ? 'text' : field.type === 'timestamp' ? 'datetime-local' : 'number'}
          {...(field.type === 'decimal' ? { step: 'any' } : {})}
          value={value}
          onChange={(event) => {
            onChange(event.target.value);
          }}
        />
      ) : (
        <select
          id={id}
          className={fieldClass}
          value={value}
          onChange={(event) => {
            onChange(event.target.value);
          }}
        >
          <option value="">{t('config.automations.test.empty')}</option>
          {choices.map((choice) => (
            <option key={choice} value={choice}>
              {field.type === 'bool' ? t(`config.automations.test.${choice}`) : choice}
            </option>
          ))}
        </select>
      )}
      {field.type === 'timestamp' ? <span className="text-xs text-wp-text-muted">{timeZone}</span> : null}
      <FieldProblems messages={messages} />
    </div>
  );
}

/** What a step would have done, in words. */
function useEffectText() {
  const t = useT('app');
  const text = useExpressionText();
  const nameText = useNameText();
  const { culture } = useCulture();
  const { list } = useListedAutomations();
  return (effect: TestEffect): string => {
    const devices = effect.devices ?? [];
    const names = (refuses: boolean) =>
      devices
        .filter((device) => device.refuses === refuses)
        .map((device) => device.name ?? device.id)
        .join(', ');
    const refused = (effect.refusedCount ?? 0) > 0 ? { count: effect.refusedCount, devices: names(true) } : undefined;
    switch (effect.kind) {
      case 'command': {
        const given = Object.entries(effect.arguments ?? {}).map(
          ([name, value]) => `${name}: ${JSON.stringify(value)}`,
        );
        return [
          t('config.automations.test.effects.command', {
            command: [commandText(text, effect.command ?? ''), ...given].join(', '),
            count: effect.deviceCount ?? 0,
            devices: names(false),
          }),
          ...(refused === undefined ? [] : [t('config.automations.test.effects.refused', refused)]),
        ].join(' ');
      }
      case 'snapshot':
      case 'bookmark':
      case 'showOnScreens':
        return [
          t(`config.automations.test.effects.${effect.kind}`, {
            count: effect.deviceCount ?? 0,
            devices: names(false),
            text: effect.text ?? '',
            hasText: (effect.text ?? '') === '' ? 'no' : 'yes',
            after: formatDuration(lasting(effect.seconds ?? 0), culture),
          }),
          ...(refused === undefined ? [] : [t('config.automations.test.effects.camerasRefused', refused)]),
        ].join(' ');
      case 'startAutomation': {
        const found = list.find((one) => one.id === effect.automationId);
        const name = found === undefined ? effect.automationId : nameText(found.document['name'] as LocalizedName);
        return t('config.automations.test.effects.startAutomation', { name });
      }
      case 'message':
        return t('config.automations.test.effects.message', { text: effect.subject ?? effect.text ?? '' });
      case 'changeAlarm':
        return t(`config.automations.test.effects.${effect.change ?? 'comment'}`);
      default:
        return t(`config.automations.test.effects.${effect.kind}`, { text: effect.text ?? '' });
    }
  };
}

function Outcome(props: { run: TestRun; document: AutomationDocument }) {
  const t = useT('app');
  const { culture } = useCulture();
  const reason = useReason();
  const typeText = useStepType();
  const wayTitle = useWayTitle();
  const effectText = useEffectText();
  const { run, document } = props;
  const steps = allSteps(document);
  const nameOf = (id: string) => {
    const step = steps.find((candidate) => candidate.id === id);
    return step === undefined ? id : `${typeText(step.type)} (${id})`;
  };
  const supposed = (what: string) => run.assumed.filter((one) => one.what === what).map((one) => one.name ?? '');
  const stepNames = supposed('step').map(nameOf);
  const values = supposed('triggerValue');
  const calendars = supposed('calendar');
  return (
    <>
      <p className="font-medium">
        {t('config.automations.test.ended', {
          status: t(`automations.status.${run.status}`),
          after: formatDuration(between(run.startedAt, run.finishedAt), culture),
        })}
      </p>
      {run.error === null ? null : <p className="text-wp-state-alarm-fg">{reason(run.error)}</p>}
      {(run.message ?? '') === '' ? null : <p>{t('config.automations.test.message', { text: run.message })}</p>}
      <ol className="flex flex-col gap-1" aria-label={t('config.automations.test.steps')}>
        {run.steps.map((step) => {
          const found = steps.find((candidate) => candidate.id === step.step);
          return (
            <li key={step.number} className="rounded border border-wp-border px-2 py-1">
              <div className="flex flex-wrap items-baseline gap-2">
                <span>{step.number}.</span>
                <span className="font-medium">{nameOf(step.step)}</span>
                {step.branch === null || found === undefined ? null : (
                  <span>{t('automations.run.way', { way: wayTitle(found, step.branch) })}</span>
                )}
                {step.completedAt === null ? <span>{t('config.automations.test.unfinished')}</span> : null}
                {step.error === null ? null : <span className="text-wp-state-alarm-fg">{reason(step.error)}</span>}
                <span className="ms-auto text-wp-text-muted">
                  {t('config.automations.test.after', {
                    time: formatDuration(between(run.startedAt, step.startedAt), culture),
                  })}
                </span>
              </div>
              {step.effects.map((effect, at) => (
                <p key={at}>{effectText(effect)}</p>
              ))}
            </li>
          );
        })}
      </ol>
      {run.stepCount > run.steps.length ? (
        <p>{t('config.automations.test.more', { count: run.stepCount - run.steps.length })}</p>
      ) : null}
      {run.failureAlarm === null ? null : (
        <p>{t('config.automations.test.failureAlarm', { text: run.failureAlarm.text ?? '' })}</p>
      )}
      {run.assumed.length === 0 ? null : (
        <section aria-label={t('config.automations.test.assumed.title')}>
          <h4 className="font-medium">{t('config.automations.test.assumed.title')}</h4>
          <ul className="list-disc ps-5">
            {stepNames.length === 0 ? null : (
              <li>{t('config.automations.test.assumed.step', { steps: stepNames.join(', ') })}</li>
            )}
            {values.length === 0 ? null : (
              <li>{t('config.automations.test.assumed.triggerValue', { names: values.join(', ') })}</li>
            )}
            {supposed('triggerCondition').length === 0 ? null : (
              <li>{t('config.automations.test.assumed.triggerCondition')}</li>
            )}
            {calendars.length === 0 ? null : (
              <li>{t('config.automations.test.assumed.calendar', { names: calendars.join(', ') })}</li>
            )}
            {supposed('deviceState').length === 0 ? null : <li>{t('config.automations.test.assumed.deviceState')}</li>}
          </ul>
        </section>
      )}
    </>
  );
}

/** What the service finds wrong with an automation, each at its step. */
export function ProblemList(props: { problems: TestAnswer['problems']; document: AutomationDocument }) {
  const codeText = useCodeText();
  const typeText = useStepType();
  return (
    <ul className="list-disc ps-5">
      {props.problems.map((problem, at) => {
        const step = /^\/nodes\/(\d+)/.exec(problem.path ?? '')?.[1];
        const node = step === undefined ? undefined : (props.document['nodes'] as unknown[])[Number(step)];
        return (
          <li key={at}>
            {isMembers(node) ? `${typeText(textOf(node['type']))} (${textOf(node['id'])}): ` : ''}
            {codeText(problem.code, problem.args)}
          </li>
        );
      })}
    </ul>
  );
}

/** An answer and the document it is about. */
export interface Tested {
  document: AutomationDocument;
  answer: TestAnswer;
}

/** Goes through the automation as it stands in the editor, without doing anything (AUT §8, §9). */
export function TestPanel(props: {
  id: string;
  document: AutomationDocument;
  tested: Tested | undefined;
  /** The automation is another one than the one that was tested. */
  outdated: boolean;
  onTested(tested: Tested | undefined): void;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const errorText = useErrorText();
  const eventTitle = useEventTitle();
  const typeText = useStepType();
  const { api } = useOperation();
  const { id, document, tested, outdated, onTested } = props;
  const { payloadOf, fieldOf } = useAutomationModel(document);
  const pastEvents = usePastEvents(document);
  const past = pastEvents?.data ?? [];
  const sampleId = useId();
  const [sample, setSample] = useState('');
  const [device, setDevice] = useState<string | undefined>(undefined);
  const [values, setValues] = useState<Readonly<Record<string, string>>>({});
  const [choices, setChoices] = useState<Readonly<Record<string, string>>>({});
  const [answers, setAnswers] = useState<Readonly<Record<string, string>>>({});
  const asked = useRef(0);
  const test = useMutation({
    mutationFn: async (body: Record<string, unknown>) =>
      (await api.send<TestAnswer>('POST', `/api/v1/automations/${id}/test`, { body })).body,
  });

  const kind = isMembers(document['trigger']) ? textOf(document['trigger']['kind']) : '';
  // An event that no longer fits the start of the automation is not sent.
  const chosen = past.find((event) => event.id === sample);
  const fields = startFields(document, payloadOf, fieldOf);
  const decided = allSteps(document).flatMap((step) => {
    const possible = choicesAt(step);
    return possible.length === 0 ? [] : [{ step, possible, choice: possible.find((one) => one === choices[step.id]) }];
  });
  const run = () => {
    const steps = Object.fromEntries(
      decided.flatMap(({ step, choice }) =>
        choice === undefined ? [] : [[step.id, outcomeOf(choice, answers[step.id] ?? '')] as const],
      ),
    );
    const turn = ++asked.current;
    onTested(undefined);
    test.mutate(
      {
        document,
        steps,
        ...(chosen === undefined
          ? { trigger: triggerBody(fields, values, deviceTriggers.includes(kind) ? device : undefined, timeZone) }
          : { sampleRecordId: chosen.id }),
      },
      {
        onSuccess: (answer) => {
          if (turn === asked.current) {
            onTested({ document, answer });
          }
        },
      },
    );
  };

  const failure = test.error === null ? undefined : errorText(test.error);
  const messagesAt = (path: string) =>
    failure?.fields.filter((one) => one.path === path).map((one) => one.message) ?? [];
  const placed = new Set([
    ...(chosen === undefined
      ? ['/trigger/device', ...fields.map((field) => `/trigger/${field.name.replace('.', '/')}`)]
      : ['/sampleRecordId']),
    ...decided.map(({ step }) => `/steps/${step.id}/answer`),
  ]);
  const unplaced = failure?.fields.filter((one) => !placed.has(one.path)) ?? [];
  const choiceText = (choice: string) =>
    choice.startsWith('answer:')
      ? ['answer:yes', 'answer:no'].includes(choice)
        ? t(`config.automations.test.answers.${choice.slice('answer:'.length)}`)
        : t('config.automations.test.answers.option', { option: choice.slice('answer:'.length) })
      : t(`config.automations.test.outcomes.${choice}`);

  return (
    <div className="flex flex-col gap-3 text-sm">
      <p>{t('config.automations.test.text')}</p>
      <p className="text-wp-text-muted">{t('config.automations.test.real')}</p>
      {pastEvents === undefined ? null : (
        <div className="flex flex-col gap-1">
          <label htmlFor={sampleId} className="font-medium">
            {t('config.automations.test.start')}
          </label>
          <select
            id={sampleId}
            className={fieldClass}
            value={chosen?.id ?? ''}
            onChange={(event) => {
              setSample(event.target.value);
            }}
          >
            <option value="">{t('config.automations.test.byHand')}</option>
            {past.map((event) => (
              <option key={event.id} value={event.id}>
                {[
                  formatDateTime(event.receivedTime, { culture, timeZone, style: 'short' }),
                  event.source?.displayName ?? '',
                  eventTitle(event),
                ].join(' – ')}
              </option>
            ))}
          </select>
          {past.length < mostOffered ? null : (
            <p className="text-xs text-wp-text-muted">{t('config.automations.test.latest', { count: mostOffered })}</p>
          )}
          {pastEvents.isPending ? null : pastEvents.isError ? (
            <p className="text-xs text-wp-state-alarm-fg">
              {t('config.automations.test.eventsUnread', { reason: errorText(pastEvents.error).title })}
            </p>
          ) : (
            <p className="text-xs text-wp-text-muted">
              {t(past.length === 0 ? 'config.automations.test.noEvents' : 'config.automations.test.events', { days })}
            </p>
          )}
          <FieldProblems messages={messagesAt('/sampleRecordId')} />
        </div>
      )}
      {chosen !== undefined ? null : (
        <>
          {deviceTriggers.includes(kind) ? (
            <div>
              <DevicePick
                label={t('config.automations.test.device')}
                value={device === undefined ? [] : [device]}
                onChange={(ids) => {
                  setDevice(ids.at(-1));
                }}
              />
              <FieldProblems messages={messagesAt('/trigger/device')} />
            </div>
          ) : null}
          {fields.map((field) => (
            <StartValue
              key={field.name}
              field={field}
              value={values[field.name] ?? ''}
              messages={messagesAt(`/trigger/${field.name.replace('.', '/')}`)}
              onChange={(value) => {
                setValues({ ...values, [field.name]: value });
              }}
            />
          ))}
        </>
      )}
      {decided.length === 0 ? null : (
        <details>
          <summary className="cursor-pointer font-medium">{t('config.automations.test.whatIf')}</summary>
          <div className="flex flex-col gap-2 pt-2">
            {decided.map(({ step, possible, choice }) => {
              const name = `${typeText(step.type)} (${step.id})`;
              return (
                <div key={step.id} className="flex flex-wrap items-center gap-2">
                  <label className="flex flex-wrap items-center gap-2">
                    {name}
                    <select
                      className={fieldClass}
                      value={choice ?? ''}
                      onChange={(event) => {
                        setChoices({ ...choices, [step.id]: event.target.value });
                      }}
                    >
                      <option value="">
                        {t(
                          `config.automations.test.outcomes.${
                            step.type === 'askOperator' ? 'nobody' : step.type === 'waitUntil' ? 'asNow' : 'succeeded'
                          }`,
                        )}
                      </option>
                      {possible.map((one) => (
                        <option key={one} value={one}>
                          {choiceText(one)}
                        </option>
                      ))}
                    </select>
                  </label>
                  {choice === 'text' ? (
                    <input
                      className={fieldClass}
                      aria-label={t('config.automations.test.answerText', { step: name })}
                      value={answers[step.id] ?? ''}
                      onChange={(event) => {
                        setAnswers({ ...answers, [step.id]: event.target.value });
                      }}
                    />
                  ) : null}
                  <FieldProblems messages={messagesAt(`/steps/${step.id}/answer`)} />
                </div>
              );
            })}
          </div>
        </details>
      )}
      <div className="flex gap-2">
        <button type="button" className={primaryButtonClass} disabled={test.isPending} onClick={run}>
          {t('config.automations.test.run')}
        </button>
        {tested === undefined ? null : (
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              onTested(undefined);
            }}
          >
            {t('config.automations.test.clear')}
          </button>
        )}
      </div>
      {failure === undefined ? null : (
        <div role="alert" className="text-wp-state-alarm-fg">
          <p>{failure.title}</p>
          {unplaced.map((one) => (
            <p key={one.path}>
              <code dir="ltr">{one.path}</code>: {one.message}
            </p>
          ))}
        </div>
      )}
      <div role="status" className="flex flex-col gap-2" data-testid="test-result">
        {tested === undefined ? null : (
          <>
            {outdated ? <p className="text-wp-text-muted">{t('config.automations.test.outdated')}</p> : null}
            {tested.answer.problems.length === 0 ? null : (
              <>
                <p>
                  {t(
                    tested.answer.run === null
                      ? 'config.automations.test.cannotRun'
                      : 'config.automations.test.warnings',
                  )}
                </p>
                <ProblemList problems={tested.answer.problems} document={tested.document} />
              </>
            )}
            {tested.answer.run === null ? null : <Outcome run={tested.answer.run} document={tested.document} />}
          </>
        )}
      </div>
    </div>
  );
}
