import { useT } from '@watchpoint/i18n';
import { useId, useState, type ReactNode } from 'react';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { valueAt } from '../shared/problems.ts';

/** What the fields of a channel read and change, by JSON pointer into its document. */
export interface ChannelForm {
  document: unknown;
  set(pointer: string, value: unknown): void;
  /** Newly typed passwords by the pointer of their field; they never come back from the server. */
  secrets: Readonly<Record<string, string>>;
  setSecret(pointer: string, value: string | undefined): void;
  messagesAt(pointer: string): string[];
  /** Whether something is wrong at or under a pointer. */
  problemUnder(pointer: string): boolean;
}

interface FieldProps {
  form: ChannelForm;
  at: string;
  /** Key under `config.notifications.fields`. */
  label: string;
  hint?: string;
}

function Labelled(
  props: FieldProps & {
    children(aria: { id: string; 'aria-describedby'?: string; 'aria-invalid': boolean }): ReactNode;
  },
) {
  const t = useT('app');
  const id = useId();
  const messages = props.form.messagesAt(props.at);
  const described = [
    ...(props.hint === undefined ? [] : [`${id}-hint`]),
    ...(messages.length === 0 ? [] : [`${id}-problems`]),
  ].join(' ');
  return (
    <div className="flex max-w-md flex-col gap-1 text-sm">
      <label htmlFor={id} className="font-medium">
        {t(`config.notifications.fields.${props.label}`)}
      </label>
      {props.children({
        id,
        'aria-invalid': messages.length > 0,
        ...(described === '' ? {} : { 'aria-describedby': described }),
      })}
      {props.hint === undefined ? null : (
        <span id={`${id}-hint`} className="text-xs text-wp-text-muted">
          {props.hint}
        </span>
      )}
      <FieldProblems messages={messages} id={`${id}-problems`} />
    </div>
  );
}

const textOf = (value: unknown) => (typeof value === 'string' || typeof value === 'number' ? String(value) : '');

/** What a technical value looks like; the same in every language. */
const examples = {
  https: 'https://',
  serial: '/dev/ttyUSB0, COM3',
  header: 'Authorization',
  scheme: 'Bearer',
  instance: 'alarm-mail',
} as const;

export function TextField(props: FieldProps & { rows?: number; example?: keyof typeof examples }) {
  const value = textOf(valueAt(props.form.document, props.at));
  const change = (text: string) => {
    props.form.set(props.at, text === '' ? undefined : text);
  };
  return (
    <Labelled {...props}>
      {(aria) =>
        props.rows === undefined ? (
          <input
            {...aria}
            dir="ltr"
            className={fieldClass}
            value={value}
            placeholder={props.example === undefined ? undefined : examples[props.example]}
            onChange={(event) => {
              change(event.target.value);
            }}
          />
        ) : (
          <textarea
            {...aria}
            dir="ltr"
            rows={props.rows}
            className={`${fieldClass} font-mono`}
            value={value}
            onChange={(event) => {
              change(event.target.value);
            }}
          />
        )
      }
    </Labelled>
  );
}

export function NumberField(props: FieldProps & { min?: number; max?: number; placeholder?: string }) {
  return (
    <Labelled {...props}>
      {(aria) => (
        <input
          {...aria}
          type="number"
          step={1}
          min={props.min}
          max={props.max}
          className={fieldClass}
          placeholder={props.placeholder}
          value={textOf(valueAt(props.form.document, props.at))}
          onChange={(event) => {
            const number = Number.parseInt(event.target.value, 10);
            props.form.set(props.at, Number.isNaN(number) ? undefined : number);
          }}
        />
      )}
    </Labelled>
  );
}

/** One of several values; their names are under `config.notifications.<names>`. */
export function ChoiceField(
  props: FieldProps & { values: readonly string[]; names: string; fallback?: string; onPick?(value: string): void },
) {
  const t = useT('app');
  return (
    <Labelled {...props}>
      {(aria) => (
        <select
          {...aria}
          className={fieldClass}
          value={textOf(valueAt(props.form.document, props.at)) || (props.fallback ?? props.values[0])}
          onChange={(event) => {
            if (props.onPick === undefined) {
              props.form.set(props.at, event.target.value);
            } else {
              props.onPick(event.target.value);
            }
          }}
        >
          {props.values.map((value) => (
            <option key={value} value={value}>
              {t(`config.notifications.${props.names}.${value}`)}
            </option>
          ))}
        </select>
      )}
    </Labelled>
  );
}

export function TickField(props: FieldProps) {
  const t = useT('app');
  const id = useId();
  return (
    <div className="flex max-w-md flex-col gap-1 text-sm">
      <label htmlFor={id} className="flex items-center gap-2">
        <input
          id={id}
          type="checkbox"
          checked={valueAt(props.form.document, props.at) === true}
          {...(props.hint === undefined ? {} : { 'aria-describedby': `${id}-hint` })}
          onChange={(event) => {
            props.form.set(props.at, event.target.checked);
          }}
        />
        {t(`config.notifications.fields.${props.label}`)}
      </label>
      {props.hint === undefined ? null : (
        <span id={`${id}-hint`} className="text-xs text-wp-text-muted">
          {props.hint}
        </span>
      )}
      <FieldProblems messages={props.form.messagesAt(props.at)} />
    </div>
  );
}

/**
 * A password, token or key: whether one is stored, never what it is. It is typed anew to change it, and taken away with
 * a button; an unchanged one stays where it is.
 */
export function SecretField(props: FieldProps) {
  const t = useT('app');
  const { form, at } = props;
  const typed = form.secrets[at];
  const stored = valueAt(form.document, at) !== undefined && valueAt(form.document, at) !== null;
  return (
    <Labelled
      {...props}
      hint={[stored && typed === undefined ? t('config.notifications.secretStored') : undefined, props.hint]
        .filter((text) => text !== undefined)
        .join(' ')}
    >
      {(aria) => (
        <div className="flex gap-2">
          <input
            {...aria}
            type="password"
            autoComplete="new-password"
            dir="ltr"
            className={`${fieldClass} flex-1`}
            placeholder={stored ? '••••••••' : undefined}
            value={typed ?? ''}
            onChange={(event) => {
              form.setSecret(at, event.target.value === '' ? undefined : event.target.value);
            }}
          />
          {stored ? (
            <button
              type="button"
              className={buttonClass}
              aria-label={t('config.notifications.forgetNamed', {
                name: t(`config.notifications.fields.${props.label}`),
              })}
              onClick={() => {
                form.setSecret(at, undefined);
                form.set(at, undefined);
              }}
            >
              {t('config.notifications.forget')}
            </button>
          ) : null}
        </div>
      )}
    </Labelled>
  );
}

const headerLines = (value: unknown) =>
  typeof value === 'object' && value !== null
    ? Object.entries(value)
        .map(([name, content]) => `${name}: ${String(content)}`)
        .join('\n')
    : '';

function headersOf(text: string): Record<string, string> | undefined {
  const pairs = text
    .split('\n')
    .filter((line) => line.trim() !== '')
    .map((line) => {
      const at = line.indexOf(':');
      return at < 0 ? [line.trim(), ''] : [line.slice(0, at).trim(), line.slice(at + 1).trim()];
    });
  return pairs.length === 0 ? undefined : (Object.fromEntries(pairs) as Record<string, string>);
}

/** Headers, one `Name: value` in a line. */
export function HeadersField(props: FieldProps) {
  const t = useT('app');
  const stored = valueAt(props.form.document, props.at);
  const [text, setText] = useState(headerLines(stored));
  // What is typed stays as it is typed; only another document replaces it.
  const shown = JSON.stringify(headersOf(text)) === JSON.stringify(stored ?? undefined) ? text : headerLines(stored);
  return (
    <Labelled {...props} hint={props.hint ?? t('config.notifications.headersHint')}>
      {(aria) => (
        <textarea
          {...aria}
          dir="ltr"
          rows={3}
          className={`${fieldClass} font-mono`}
          value={shown}
          onChange={(event) => {
            setText(event.target.value);
            props.form.set(props.at, headersOf(event.target.value));
          }}
        />
      )}
    </Labelled>
  );
}

/** Values separated by commas. */
export function ListField(props: FieldProps) {
  const stored = valueAt(props.form.document, props.at);
  const values = Array.isArray(stored) ? (stored as string[]) : [];
  const [text, setText] = useState(values.join(', '));
  const parse = (from: string) =>
    from
      .split(',')
      .map((value) => value.trim())
      .filter((value) => value !== '');
  return (
    <Labelled {...props}>
      {(aria) => (
        <input
          {...aria}
          dir="ltr"
          className={fieldClass}
          value={parse(text).join() === values.join() ? text : values.join(', ')}
          onChange={(event) => {
            setText(event.target.value);
            const next = parse(event.target.value);
            props.form.set(props.at, next.length === 0 ? undefined : next);
          }}
        />
      )}
    </Labelled>
  );
}
