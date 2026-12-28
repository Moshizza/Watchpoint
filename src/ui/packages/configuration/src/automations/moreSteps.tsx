import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { LocalizedNameInput } from '@watchpoint/ui';
import { Trash2 } from 'lucide-react';
import { DurationField } from '../alarms/alarmFields.tsx';
import { MultiPick } from '../alarms/ScopeBuilder.tsx';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { useNameText } from '../registry/queries.ts';
import type { LocalizedName } from '../shared/configApi.ts';
import { buttonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { useSystemApi } from '../system/systemApi.ts';
import type { FlowDocument } from './flow.ts';
import { ChoicePart, isMembers, KeptAsItIs, NumberPart, TextPart, textOf, withMember, type Members } from './parts.tsx';
import { alarmNames } from './placeholders.ts';
import { PlaceholderText } from './PlaceholderText.tsx';
import { useListedAutomations } from './queries.ts';
import {
  OnFailure,
  PartProblems,
  PeopleLists,
  PlaceholderHint,
  useWords,
  ValuesForm,
  type SetStepProps,
  type StepFormProps,
} from './stepParts.tsx';

const listOf = (value: unknown): unknown[] => (Array.isArray(value) ? (value as unknown[]) : []);

/** A name that none of `taken` has: `case1`, `case2`… */
function freeName(base: string, taken: readonly string[]): string {
  let count = 1;
  while (taken.includes(`${base}${String(count)}`)) {
    count += 1;
  }
  return `${base}${String(count)}`;
}

/** Changes, comments on or closes an alarm: that of the start, or one a step before it raised. */
export function AlarmStep(props: SetStepProps) {
  const t = useT('app');
  const { step, pointer, parts, document, set } = props;
  const names = alarmNames(document, step);
  const text = (name: 'comment' | 'text' | 'report', label: string) => (
    <>
      <PlaceholderText
        label={label}
        pointer={`${pointer}/${name}`}
        parts={parts}
        document={document}
        step={step}
        value={step[name]}
        lines={3}
        onChange={(value) => {
          if (name === 'text') {
            props.onChange({ ...step, text: value });
          } else {
            set(name, value);
          }
        }}
      />
      <PlaceholderHint document={document} />
    </>
  );
  return (
    <>
      <ChoicePart
        label={t('config.automations.steps.alarm')}
        pointer={`${pointer}/alarm`}
        parts={parts}
        value={step['alarm']}
        empty={t('config.registry.links.pick')}
        options={names.map((name) => ({
          value: `{{${name}}}`,
          label:
            name === 'trigger.alarm'
              ? t('config.automations.steps.alarms.trigger')
              : t('config.automations.steps.alarms.raised', { step: name.split('.')[1] ?? '' }),
        }))}
        {...(names.length === 0 ? { hint: t('config.automations.steps.noAlarm') } : {})}
        onChange={(alarm) => {
          props.onChange({ ...step, alarm });
        }}
      />
      {step.type === 'updateAlarm' ? (
        <>
          <NumberPart
            label={t('config.automations.steps.newPriority')}
            pointer={`${pointer}/priority`}
            parts={parts}
            value={step['priority']}
            min={1}
            max={1000}
            onChange={(value) => {
              set('priority', value);
            }}
          />
          {text('comment', t('config.automations.steps.comment'))}
        </>
      ) : step.type === 'comment' ? (
        text('text', t('config.automations.steps.comment'))
      ) : (
        text('report', t('config.automations.steps.report'))
      )}
      <OnFailure {...props} />
    </>
  );
}

const audienceLists = { group: 'groups', user: 'users' } as const;
/** The languages a question can have beside its own text. */
const questionLanguages = ['en', 'fr', 'ar'] as const;

/** Workstations by name; for who may not see them, those that are chosen stay as they are. */
function WorkstationsPick(props: { value: string[]; onChange(ids: string[]): void }) {
  const t = useT('app');
  const system = useSystemApi();
  const mayView = usePermission('admin.workstations.view').allowed;
  const all = useQuery({
    queryKey: ['automations', 'workstations'],
    queryFn: () => system.workstations(),
    enabled: mayView,
    retry: false,
  });
  const known = (all.data ?? []).filter((station) => station.revokedAt === null || props.value.includes(station.id));
  if (known.length === 0 && props.value.length === 0) {
    return null;
  }
  return (
    <MultiPick
      legend={t('config.automations.steps.workstations')}
      testId="step-workstations"
      options={[
        ...known.map((station) => ({ id: station.id, label: station.name })),
        ...props.value.filter((id) => !known.some((station) => station.id === id)).map((id) => ({ id, label: id })),
      ]}
      value={props.value}
      onChange={props.onChange}
    />
  );
}

/** Asks somebody and waits for the answer (AUT §7.4). */
export function AskStep(props: SetStepProps) {
  const t = useT('app');
  const words = useWords();
  const nameText = useNameText();
  const { step, pointer, parts, document, set } = props;
  const audience = isMembers(step['audience']) ? step['audience'] : {};
  const question = isMembers(step['text']) ? step['text'] : {};
  const translations = isMembers(question['translations']) ? question['translations'] : {};
  const kind = textOf(step['kind']);
  const options = listOf(step['options']).filter(isMembers);
  const setOptions = (next: Members[]) => {
    const keys = next.map((option) => option['key']);
    // The answer that counts when nobody gave one is one of the options.
    const rest = keys.includes(step['default']) ? step : withMember(step, 'default', undefined);
    props.onChange({ ...rest, id: step.id, type: step.type, options: next });
  };
  const answers =
    kind === 'confirm'
      ? words('steps.confirmations', ['yes', 'no'])
      : options.map((option) => ({
          value: textOf(option['key']),
          label: nameText(option['label'] as LocalizedName | undefined) || textOf(option['key']),
        }));
  return (
    <>
      <PeopleLists
        label={t('config.automations.steps.audience')}
        testId="step-audience"
        lists={audienceLists}
        value={audience}
        none={t('config.automations.steps.nobodyAsked')}
        onChange={(next) => {
          props.onChange({ ...step, audience: next });
        }}
      />
      <WorkstationsPick
        value={listOf(audience['workstations']) as string[]}
        onChange={(ids) => {
          props.onChange({
            ...step,
            audience: withMember(audience, 'workstations', ids.length === 0 ? undefined : ids),
          });
        }}
      />
      <PartProblems form={props} member="audience" />
      <PlaceholderText
        label={t('config.automations.steps.question')}
        pointer={`${pointer}/text/default`}
        parts={parts}
        document={document}
        step={step}
        value={question['default']}
        lines={2}
        onChange={(value) => {
          props.onChange({ ...step, text: { ...question, default: value } });
        }}
      />
      <PlaceholderHint document={document} />
      <details className="text-sm">
        <summary className="cursor-pointer">{t('config.automations.steps.translations')}</summary>
        <div className="flex flex-col gap-2 pt-2">
          {questionLanguages.map((language) => (
            <PlaceholderText
              key={language}
              label={t(`config.automations.steps.languages.${language}`)}
              pointer={`${pointer}/text/translations/${language}`}
              parts={parts}
              document={document}
              step={step}
              value={translations[language]}
              onChange={(value) => {
                const next = withMember(translations, language, value);
                props.onChange({
                  ...step,
                  text: withMember(question, 'translations', Object.keys(next).length === 0 ? undefined : next),
                });
              }}
            />
          ))}
        </div>
      </details>
      <ChoicePart
        label={t('config.automations.steps.answerKind')}
        pointer={`${pointer}/kind`}
        parts={parts}
        value={kind}
        options={words('steps.answerKinds', ['confirm', 'choose', 'text'])}
        onChange={(next) => {
          const rest = withMember(withMember(step, 'options', undefined), 'default', undefined);
          props.onChange({
            ...rest,
            id: step.id,
            type: step.type,
            kind: next,
            ...(next === 'choose'
              ? { options: ['option1', 'option2'].map((key) => ({ key, label: { default: '' } })) }
              : {}),
          });
        }}
      />
      {kind === 'choose' ? (
        <fieldset className="flex flex-col gap-2 text-sm">
          <legend className="font-medium">{t('config.automations.steps.options')}</legend>
          <p className="text-xs text-wp-text-muted">{t('config.automations.steps.optionsHint')}</p>
          {options.map((option, index) => (
            <div key={index} className="flex flex-wrap items-end gap-3" data-testid="question-option">
              <TextPart
                label={t('config.automations.steps.optionKey')}
                pointer={`${pointer}/options/${String(index)}/key`}
                parts={parts}
                ltr
                value={option['key']}
                onChange={(key) => {
                  const next = options.map((other, at) => (at === index ? { ...other, key } : other));
                  props.onChange({
                    ...step,
                    options: next,
                    ...(step['default'] === option['key'] && key !== '' ? { default: key } : {}),
                  });
                }}
              />
              <LocalizedNameInput
                label={t('config.automations.steps.optionLabel')}
                value={(option['label'] as LocalizedName | undefined) ?? { default: '' }}
                onChange={(label) => {
                  setOptions(options.map((other, at) => (at === index ? { ...other, label } : other)));
                }}
              />
              <button
                type="button"
                className={buttonClass}
                aria-label={t('config.automations.rows.remove', {
                  name: textOf(option['key']) || String(index + 1),
                })}
                disabled={options.length <= 1}
                onClick={() => {
                  setOptions(options.filter((_, at) => at !== index));
                }}
              >
                <Trash2 aria-hidden="true" className="size-4" />
              </button>
              <FieldProblems messages={parts.messagesUnder(`${pointer}/options/${String(index)}/label`)} />
            </div>
          ))}
          <button
            type="button"
            className={`${buttonClass} self-start`}
            disabled={options.length >= 10}
            onClick={() => {
              const key = freeName(
                'option',
                options.map((option) => textOf(option['key'])),
              );
              setOptions([...options, { key, label: { default: '' } }]);
            }}
          >
            {t('config.automations.steps.addOption')}
          </button>
          <FieldProblems messages={parts.messagesAt(`${pointer}/options`)} />
        </fieldset>
      ) : null}
      <DurationField
        label={t('config.automations.steps.timeout')}
        value={textOf(step['timeout'])}
        maxSeconds={7 * 24 * 3600}
        messages={parts.messagesUnder(`${pointer}/timeout`)}
        onChange={(value) => {
          set('timeout', value);
        }}
      />
      {kind === 'text' ? (
        <TextPart
          label={t('config.automations.steps.default')}
          pointer={`${pointer}/default`}
          parts={parts}
          value={step['default']}
          hint={t('config.automations.steps.defaultHint')}
          onChange={(value) => {
            set('default', value);
          }}
        />
      ) : (
        <ChoicePart
          label={t('config.automations.steps.default')}
          pointer={`${pointer}/default`}
          parts={parts}
          value={step['default']}
          empty={t('config.automations.steps.noDefault')}
          options={answers}
          hint={t('config.automations.steps.defaultHint')}
          onChange={(value) => {
            set('default', value);
          }}
        />
      )}
      <OnFailure {...props} />
    </>
  );
}

const valueKinds: Readonly<Record<string, string>> = { bool: 'boolean', int: 'integer', decimal: 'number' };

/** Starts another automation, with what that one asks for (AUT §7.8). */
export function StartStep(props: SetStepProps) {
  const t = useT('app');
  const words = useWords();
  const nameText = useNameText();
  const { step, pointer, parts, set } = props;
  const { list } = useListedAutomations();
  // Only those that are started by others: every other one is refused.
  const callable = list.filter((automation) => {
    const trigger = automation.document['trigger'];
    return isMembers(trigger) && trigger['kind'] === 'called';
  });
  const chosen = textOf(step['automationId']);
  const called = callable.find((automation) => automation.id === chosen);
  const trigger = called?.document['trigger'];
  const parameters = (isMembers(trigger) ? listOf(trigger['parameters']) : []).filter(isMembers);
  const given = isMembers(step['parameters']) ? step['parameters'] : {};
  const waits = step['await'] === 'finished';
  return (
    <>
      <ChoicePart
        label={t('config.automations.steps.automation')}
        pointer={`${pointer}/automationId`}
        parts={parts}
        value={chosen}
        empty={t('config.registry.links.pick')}
        options={[
          ...(chosen === '' || called !== undefined
            ? []
            : [{ value: chosen, label: t('config.automations.steps.otherAutomation') }]),
          ...callable.map((automation) => ({
            value: automation.id,
            label: nameText(automation.document['name'] as LocalizedName | undefined),
          })),
        ]}
        hint={t('config.automations.steps.automationHint')}
        onChange={(automationId) => {
          // The values are those of the automation.
          props.onChange({ ...withMember(step, 'parameters', undefined), id: step.id, type: step.type, automationId });
        }}
      />
      {called !== undefined ? (
        <ValuesForm
          key={chosen}
          title={t('config.automations.steps.parameters')}
          member="parameters"
          form={props}
          values={given}
          fields={parameters.map((parameter) => ({
            name: textOf(parameter['name']),
            title: textOf(parameter['name']),
            required: parameter['required'] === true,
            schema: { type: valueKinds[textOf(parameter['type'])] ?? 'string' },
          }))}
          onChange={(values) => {
            set('parameters', values);
          }}
        />
      ) : step['parameters'] === undefined ? null : (
        <KeptAsItIs value={step['parameters']} />
      )}
      <ChoicePart
        label={t('config.automations.steps.await')}
        pointer={`${pointer}/await`}
        parts={parts}
        value={step['await'] ?? 'started'}
        options={words('steps.callAwaits', ['started', 'finished'])}
        onChange={(value) => {
          // Only a step that waits has a time.
          props.onChange({ ...withMember(step, 'timeout', undefined), id: step.id, type: step.type, await: value });
        }}
      />
      {waits ? (
        <DurationField
          label={t('config.automations.steps.timeout')}
          value={textOf(step['timeout']) === '' ? undefined : textOf(step['timeout'])}
          optional
          maxSeconds={7 * 24 * 3600}
          messages={parts.messagesUnder(`${pointer}/timeout`)}
          onChange={(value) => {
            set('timeout', value);
          }}
        />
      ) : null}
      <OnFailure {...props} />
    </>
  );
}

const literalKinds = ['string', 'number', 'boolean'] as const;
const literalOf = (kind: string): unknown => (kind === 'number' ? 0 : kind === 'boolean' ? true : '');

/** The values of a `switch`, each with a way of its own; the names of the ways are the editor's. */
export function CasesForm(props: StepFormProps) {
  const t = useT('app');
  const words = useWords();
  const { step, pointer, parts } = props;
  const cases = listOf(step['cases']);
  const write = (next: unknown[]) => {
    props.onChange({ ...step, cases: next });
  };
  return (
    <fieldset className="flex flex-col gap-2 text-sm">
      <legend className="font-medium">{t('config.automations.steps.cases')}</legend>
      {cases.map((given, index) => {
        const row = isMembers(given) ? given : {};
        const at = `${pointer}/cases/${String(index)}`;
        const value = row['equals'];
        const kind = typeof value;
        const isFilled = props.filled?.has(textOf(row['branch'])) === true;
        const change = (equals: unknown) => {
          write(cases.map((other, place) => (place === index ? { ...row, equals } : other)));
        };
        const label = t('config.automations.steps.equals');
        return (
          <div key={index} className="flex flex-wrap items-end gap-3" data-testid="switch-case">
            <ChoicePart
              label={t('config.automations.rows.type')}
              pointer={`${at}/type`}
              parts={parts}
              value={kind}
              options={words('steps.literals', literalKinds)}
              onChange={(next) => {
                change(literalOf(next));
              }}
            />
            {kind === 'boolean' ? (
              <ChoicePart
                label={label}
                pointer={`${at}/equals`}
                parts={parts}
                value={String(value)}
                options={[
                  { value: 'true', label: t('config.alarms.trigger.yes') },
                  { value: 'false', label: t('config.alarms.trigger.no') },
                ]}
                onChange={(next) => {
                  change(next === 'true');
                }}
              />
            ) : kind === 'number' ? (
              <NumberPart
                label={label}
                pointer={`${at}/equals`}
                parts={parts}
                whole={false}
                value={value}
                onChange={(next) => {
                  change(next ?? 0);
                }}
              />
            ) : (
              <TextPart label={label} pointer={`${at}/equals`} parts={parts} value={value} onChange={change} />
            )}
            <button
              type="button"
              className={buttonClass}
              aria-label={t('config.automations.rows.remove', { name: String(value ?? index + 1) })}
              disabled={isFilled || cases.length <= 1}
              title={isFilled ? t('config.automations.steps.filled') : undefined}
              onClick={() => {
                write(cases.filter((_, place) => place !== index));
              }}
            >
              <Trash2 aria-hidden="true" className="size-4" />
            </button>
            <FieldProblems messages={parts.messagesUnder(`${at}/branch`)} />
          </div>
        );
      })}
      <p className="text-xs text-wp-text-muted">{t('config.automations.steps.casesHint')}</p>
      <button
        type="button"
        className={`${buttonClass} self-start`}
        disabled={cases.length >= 20}
        onClick={() => {
          const branch = freeName(
            'case',
            cases.map((given) => (isMembers(given) ? textOf(given['branch']) : '')),
          );
          const last = cases.at(-1);
          write([...cases, { branch, equals: literalOf(isMembers(last) ? typeof last['equals'] : 'string') }]);
        }}
      >
        {t('config.automations.steps.addCase')}
      </button>
      <FieldProblems messages={parts.messagesAt(`${pointer}/cases`)} />
    </fieldset>
  );
}

/** The ways a `parallel` goes at the same time; their steps stand below, each way with its name. */
export function ParallelForm(props: SetStepProps) {
  const t = useT('app');
  const words = useWords();
  const { step, pointer, parts, set } = props;
  const ways = listOf(step['branches']);
  const write = (branches: unknown[]) => {
    props.onChange({ ...step, branches });
  };
  return (
    <>
      <ChoicePart
        label={t('config.automations.steps.join')}
        pointer={`${pointer}/join`}
        parts={parts}
        value={step['join']}
        options={words('steps.joins', ['all', 'any'])}
        onChange={(value) => {
          set('join', value);
        }}
      />
      <fieldset className="flex flex-col gap-2 text-sm">
        <legend className="font-medium">{t('config.automations.steps.parallelWays')}</legend>
        {ways.map((given, index) => {
          const way: FlowDocument = isMembers(given) ? given : {};
          const isFilled = listOf(way['nodes']).length > 0;
          return (
            <div key={index} className="flex flex-wrap items-end gap-3" data-testid="parallel-way">
              <TextPart
                label={t('config.automations.rows.name')}
                pointer={`${pointer}/branches/${String(index)}/name`}
                parts={parts}
                ltr
                value={way['name']}
                onChange={(name) => {
                  write(ways.map((other, place) => (place === index ? { ...way, name } : other)));
                }}
              />
              <button
                type="button"
                className={buttonClass}
                aria-label={t('config.automations.rows.remove', { name: textOf(way['name']) || String(index + 1) })}
                disabled={isFilled || ways.length <= 1}
                title={isFilled ? t('config.automations.steps.filled') : undefined}
                onClick={() => {
                  write(ways.filter((_, place) => place !== index));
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
          disabled={ways.length >= 10}
          onClick={() => {
            const name = freeName(
              'way',
              ways.map((way) => (isMembers(way) ? textOf(way['name']) : '')),
            );
            write([...ways, { name, nodes: [], edges: [] }]);
          }}
        >
          {t('config.automations.steps.addWay')}
        </button>
      </fieldset>
    </>
  );
}
