import type { ExpressionEnvironment } from '@watchpoint/expressions';
import { useCulture, useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { DurationField, isoSeconds } from '../alarms/alarmFields.tsx';
import { durationText } from '../alarms/summary.ts';
import { FieldProblems, type EditorParts } from '../forms/ObjectEditor.tsx';
import { RecipientsField } from '../notifications/recipients.tsx';
import { deviceTriggers, type AutomationDocument } from './automationTypes.ts';
import type { StepNode } from './flow.ts';
import { ChoicePart, isMembers, KeptAsItIs, NumberPart, textOf, withMember, type Members } from './parts.tsx';
import { PlaceholderText } from './PlaceholderText.tsx';

export interface StepFormProps {
  step: StepNode;
  /** Where the step stands in the document. */
  pointer: string;
  parts: EditorParts;
  document: AutomationDocument;
  env: ExpressionEnvironment;
  /** The outcomes whose way has steps: they are taken out first. */
  filled?: ReadonlySet<string>;
  onChange(step: StepNode): void;
}

/** A form that sets one member at a time; an empty one is left out. */
export interface SetStepProps extends StepFormProps {
  set(name: string, value: unknown): void;
}

export const triggerDevice = '{{trigger.device}}';
export const triggerPlace = '{{trigger.location}}';

export const hasTriggerDevice = (document: AutomationDocument) => {
  const trigger = document['trigger'];
  return isMembers(trigger) && deviceTriggers.includes(textOf(trigger['kind']));
};

/** The words of a list as options, with their texts under `config.automations.<key>`. */
export function useWords() {
  const t = useT('app');
  return (key: string, words: readonly string[]) =>
    words.map((value) => ({ value, label: t(`config.automations.${key}.${value}`) }));
}

/** What happens after the step failed; without a choice, what the automation says. */
export function OnFailure(props: SetStepProps) {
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

export function PlaceholderHint(props: { document: AutomationDocument }) {
  const t = useT('app');
  return (
    <p className="text-xs text-wp-text-muted">
      {t('config.automations.placeholders')}{' '}
      <code dir="ltr">{hasTriggerDevice(props.document) ? '{{trigger.deviceName}}' : '{{trigger.time}}'}</code>
    </p>
  );
}

/** Several people chosen by name, as the document has them: a list of ids for each kind. */
export function PeopleLists<Kind extends 'user' | 'group' | 'contact' | 'roster'>(props: {
  label: string;
  testId: string;
  /** The member of the document for each kind that can be chosen. */
  lists: Readonly<Record<Kind, string>>;
  value: unknown;
  none: string;
  onChange(value: Members): void;
}) {
  const given = isMembers(props.value) ? props.value : {};
  const entries = Object.entries(props.lists) as [Kind, string][];
  const chosen = entries.flatMap(([kind, list]) =>
    (Array.isArray(given[list]) ? (given[list] as unknown[]) : []).map((id) => ({ [kind]: id })),
  );
  return (
    <RecipientsField
      label={props.label}
      testId={props.testId}
      recipients={chosen}
      kinds={entries.map(([kind]) => kind)}
      none={props.none}
      max={100}
      onChange={(next) => {
        let changed = given;
        for (const [kind, list] of entries) {
          const ids = next.flatMap((recipient) =>
            isMembers(recipient) && typeof recipient[kind] === 'string' ? [recipient[kind]] : [],
          );
          changed = withMember(changed, list, ids.length === 0 ? undefined : ids);
        }
        props.onChange(changed);
      }}
    />
  );
}

/** A value a command or another automation asks for, as its schema describes it (MOD §4). */
export interface ValueField {
  name: string;
  title: string;
  required: boolean;
  /** `type`, `enum`, `minimum`, `maximum`. */
  schema: Members;
  /** The text of a value of `enum`. */
  valueText?(value: string): string;
}

const typedByForm = new Set(['string', 'integer', 'number', 'boolean', 'duration', 'timestamp']);

/** What was typed as text, in the type it is for; a placeholder and what does not fit stay text. */
function readAs(schema: Members, text: string): unknown {
  const type = textOf(schema['type']);
  return type === 'boolean' && (text === 'true' || text === 'false')
    ? text === 'true'
    : (type === 'integer' || type === 'number') && text.trim() !== '' && Number.isFinite(Number(text))
      ? Number(text)
      : text;
}

/** One value, by its type; as text it can also be a placeholder. */
function ValueInput(props: {
  field: ValueField;
  value: unknown;
  asText: boolean;
  pointer: string;
  form: StepFormProps;
  onChange(value: unknown): void;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const { field, value, asText, pointer, form, onChange } = props;
  const { schema } = field;
  const type = textOf(schema['type']);
  const choices = Array.isArray(schema['enum']) ? (schema['enum'] as unknown[]) : undefined;
  const label = field.required ? `${field.title} *` : field.title;
  const [least, most] = [schema['minimum'], schema['maximum']];
  const shown = (limit: unknown) => (type === 'duration' ? durationText(textOf(limit), culture) : String(limit));
  const hint =
    least !== undefined && most !== undefined
      ? { hint: t('config.automations.steps.between', { min: shown(least), max: shown(most) }) }
      : {};
  const common = { label, pointer, parts: form.parts };
  if (type !== '' && !typedByForm.has(type)) {
    // A list or an object: nothing here can write one.
    return value === undefined ? null : (
      <div className="flex flex-col gap-1 text-sm">
        <span className="font-medium">{label}</span>
        <KeptAsItIs value={value} />
      </div>
    );
  }
  if (!asText && (choices !== undefined || type === 'boolean')) {
    const values = choices ?? [true, false];
    return (
      <ChoicePart
        {...common}
        value={value === undefined ? '' : String(value)}
        empty={t(`config.automations.steps.${field.required ? 'choose' : 'notSet'}`)}
        options={values.map((one) => ({
          value: String(one),
          label:
            choices === undefined
              ? t(`config.alarms.trigger.${one === true ? 'yes' : 'no'}`)
              : (field.valueText?.(String(one)) ?? String(one)),
        }))}
        onChange={(next) => {
          onChange(values.find((one) => String(one) === next));
        }}
      />
    );
  }
  if (!asText && (type === 'integer' || type === 'number')) {
    return (
      <NumberPart
        {...common}
        {...hint}
        whole={type === 'integer'}
        {...(typeof least === 'number' ? { min: least } : {})}
        {...(typeof most === 'number' ? { max: most } : {})}
        value={value}
        onChange={onChange}
      />
    );
  }
  if (!asText && type === 'duration') {
    const limit = isoSeconds(textOf(most));
    return (
      <div className="flex flex-col gap-1">
        <DurationField
          label={label}
          value={textOf(value) === '' ? undefined : textOf(value)}
          optional
          {...(limit === undefined ? {} : { maxSeconds: limit })}
          messages={form.parts.messagesUnder(pointer)}
          onChange={(next) => {
            onChange(next ?? undefined);
          }}
        />
        {hint.hint === undefined ? null : <span className="text-xs text-wp-text-muted">{hint.hint}</span>}
      </div>
    );
  }
  return (
    <PlaceholderText
      {...common}
      {...hint}
      document={form.document}
      step={form.step}
      value={value === undefined || typeof value === 'string' ? value : JSON.stringify(value)}
      onChange={(text) => {
        onChange(text === '' ? undefined : readAs(schema, text));
      }}
    />
  );
}

/**
 * The values a command or another automation asks for, each by its type; or all as text, so that each can also be a
 * placeholder. One that is not set is left out, and what is not asked for (of a later version) is kept.
 */
export function ValuesForm(props: {
  title: string;
  fields: readonly ValueField[];
  values: Members;
  /** The member of the step they stand in. */
  member: string;
  form: StepFormProps;
  onChange(values: Members | undefined): void;
}) {
  const t = useT('app');
  const { fields, values, form } = props;
  const pointer = `${form.pointer}/${props.member}`;
  // In a text a placeholder is no surprise; elsewhere the value can only be shown as text.
  const hasPlaceholder = fields.some(
    ({ name, schema }) =>
      (textOf(schema['type']) !== 'string' || schema['enum'] !== undefined) && textOf(values[name]).includes('{{'),
  );
  const [asText, setAsText] = useState(hasPlaceholder);
  if (fields.length === 0) {
    return null;
  }
  return (
    <fieldset className="flex flex-col gap-2 text-sm">
      <legend className="font-medium">{props.title}</legend>
      <label className="flex items-center gap-2">
        <input
          type="checkbox"
          checked={asText || hasPlaceholder}
          disabled={hasPlaceholder}
          onChange={(event) => {
            setAsText(event.target.checked);
          }}
        />
        {t('config.automations.steps.argumentsAsText')}
      </label>
      {fields.map((field) => (
        <div key={field.name} data-testid={`schema-field-${field.name}`}>
          <ValueInput
            field={field}
            value={values[field.name]}
            asText={asText || hasPlaceholder}
            pointer={`${pointer}/${field.name}`}
            form={form}
            onChange={(value) => {
              const next = withMember(values, field.name, value);
              props.onChange(Object.keys(next).length === 0 ? undefined : next);
            }}
          />
        </div>
      ))}
      <FieldProblems messages={form.parts.messagesAt(pointer)} />
    </fieldset>
  );
}

/** Problems of a part that has no field of its own. */
export const PartProblems = (props: { form: StepFormProps; member: string }) => (
  <FieldProblems messages={props.form.parts.messagesUnder(`${props.form.pointer}/${props.member}`)} />
);
