import { useT } from '@watchpoint/i18n';
import { Checkbox, Field, LocalizedNameInput, Select, TextArea, TextInput } from '@watchpoint/ui';
import { useId, useState } from 'react';
import { FieldProblems, type EditorParts } from '../forms/ObjectEditor.tsx';
import { ProblemField } from '../registry/fields.tsx';
import type { LocalizedName } from '../shared/configApi.ts';

/** The problems at `path` or under it, without those that the parts named in `shownBelow` show themselves. */
export function OwnProblems(props: { parts: EditorParts; path: string; shownBelow?: readonly string[] }) {
  const { parts, path } = props;
  const below = (props.shownBelow ?? []).map((member) => `${path}/${member}/`);
  const messages = Object.entries(parts.errors)
    .filter(([at]) => (at === path || at.startsWith(`${path}/`)) && !below.some((prefix) => at.startsWith(prefix)))
    .map(([, message]) => message);
  return <FieldProblems messages={messages} />;
}

/** A choice with its label. */
export function Choice(props: {
  label: string;
  value: string;
  options: readonly { value: string; text: string }[];
  onChange: (value: string) => void;
  /** The text of the empty choice; without it there is none. */
  empty?: string;
}) {
  const gone = props.value !== '' && !props.options.some((o) => o.value === props.value);
  return (
    <Field label={props.label}>
      <Select
        size="sm"
        value={props.value}
        onChange={(event) => {
          props.onChange(event.target.value);
        }}
      >
        {props.empty !== undefined || props.value === '' ? <option value="">{props.empty ?? ''}</option> : null}
        {gone ? <option value={props.value}>{props.value}</option> : null}
        {props.options.map((option) => (
          <option key={option.value} value={option.value}>
            {option.text}
          </option>
        ))}
      </Select>
    </Field>
  );
}

export function TextField(props: {
  label: string;
  value: string;
  onChange: (value: string) => void;
  mono?: boolean;
  messages?: readonly string[];
}) {
  return (
    <ProblemField label={props.label} messages={props.messages}>
      <TextInput
        size="sm"
        {...(props.mono === true ? { className: 'font-mono' } : {})}
        {...(props.mono === true ? { dir: 'ltr' } : {})}
        value={props.value}
        onChange={(event) => {
          props.onChange(event.target.value);
        }}
      />
    </ProblemField>
  );
}

export function Check(props: { label: string; checked: boolean; onChange: (checked: boolean) => void }) {
  return (
    <Checkbox
      checked={props.checked}
      onChange={(event) => {
        props.onChange(event.target.checked);
      }}
    >
      {props.label}
    </Checkbox>
  );
}

/** A text in the languages of the site that may be left out: empty is none. */
export function OptionalName(props: {
  label: string;
  value: LocalizedName | null | undefined;
  onChange: (value: LocalizedName | undefined) => void;
}) {
  return (
    <LocalizedNameInput
      label={props.label}
      value={props.value ?? { default: '' }}
      onChange={(next) => {
        const some = next.default !== '' || Object.keys(next.translations ?? {}).length > 0;
        props.onChange(some ? { translations: {}, ...next } : undefined);
      }}
    />
  );
}

const languages = ['', 'fr', 'ar'] as const;

/** A long text in the languages of the site. */
export function LongText(props: { label: string; value: LocalizedName; onChange: (value: LocalizedName) => void }) {
  const t = useT('app');
  const id = useId();
  const [language, setLanguage] = useState<(typeof languages)[number]>('');
  const { value } = props;
  const translations = value.translations ?? {};
  const text = language === '' ? value.default : (translations[language] ?? '');
  const set = (next: string) => {
    if (language === '') {
      props.onChange({ ...value, translations, default: next });
      return;
    }
    const others = Object.fromEntries(Object.entries(translations).filter(([l]) => l !== language));
    props.onChange({ ...value, translations: next === '' ? others : { ...others, [language]: next } });
  };
  return (
    <div className="flex flex-col gap-1 text-sm">
      <div className="flex items-end justify-between gap-2">
        <label htmlFor={id} className="font-semibold">
          {props.label}
        </label>
        <Select
          aria-label={t('config.reports.language')}
          size="sm"
          className="w-auto!"
          value={language}
          onChange={(event) => {
            setLanguage(event.target.value as (typeof languages)[number]);
          }}
        >
          {languages.map((l) => (
            <option key={l} value={l}>
              {l === '' ? t('form.defaultLanguage') : l}
            </option>
          ))}
        </Select>
      </div>
      <TextArea
        id={id}
        rows={4}

        dir={language === 'ar' ? 'rtl' : language === 'fr' ? 'ltr' : 'auto'}
        value={text}
        onChange={(event) => {
          set(event.target.value);
        }}
      />
    </div>
  );
}
