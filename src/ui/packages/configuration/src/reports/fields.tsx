import { useT } from '@watchpoint/i18n';
import { LocalizedNameInput } from '@watchpoint/ui';
import { useId, useState, type ReactNode } from 'react';
import { FieldProblems, type EditorParts } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';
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
  const id = useId();
  const gone = props.value !== '' && !props.options.some((o) => o.value === props.value);
  return (
    <div className="flex flex-col gap-1 text-sm">
      <label htmlFor={id} className="text-xs">
        {props.label}
      </label>
      <select
        id={id}
        className={fieldClass}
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
      </select>
    </div>
  );
}

export function TextField(props: {
  label: string;
  value: string;
  onChange: (value: string) => void;
  mono?: boolean;
  children?: ReactNode;
}) {
  const id = useId();
  return (
    <div className="flex flex-col gap-1 text-sm">
      <label htmlFor={id} className="text-xs">
        {props.label}
      </label>
      <input
        id={id}
        className={`${fieldClass} ${props.mono === true ? 'font-mono' : ''}`}
        {...(props.mono === true ? { dir: 'ltr' } : {})}
        value={props.value}
        onChange={(event) => {
          props.onChange(event.target.value);
        }}
      />
      {props.children}
    </div>
  );
}

export function Check(props: { label: string; checked: boolean; onChange: (checked: boolean) => void }) {
  return (
    <label className="flex items-center gap-2 text-sm">
      <input
        type="checkbox"
        checked={props.checked}
        onChange={(event) => {
          props.onChange(event.target.checked);
        }}
      />
      {props.label}
    </label>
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
        <label htmlFor={id} className="text-xs">
          {props.label}
        </label>
        <select
          aria-label={t('config.reports.language')}
          className={fieldClass}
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
        </select>
      </div>
      <textarea
        id={id}
        rows={4}
        className={fieldClass}
        dir={language === 'ar' ? 'rtl' : language === 'fr' ? 'ltr' : 'auto'}
        value={text}
        onChange={(event) => {
          set(event.target.value);
        }}
      />
    </div>
  );
}
