import { useT } from '@watchpoint/i18n';
import { useId, type ReactNode } from 'react';
import { FieldProblems, type EditorParts } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';

export type Members = Record<string, unknown>;

export const isMembers = (value: unknown): value is Members =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

/** `members` with one of them set; an empty one is left out, everything else is kept. */
export function withMember(members: Members, name: string, value: unknown): Members {
  const next = { ...members };
  if (value === undefined || value === null || value === '') {
    Reflect.deleteProperty(next, name);
  } else {
    next[name] = value;
  }
  return next;
}

export const textOf = (value: unknown): string => (typeof value === 'string' ? value : '');

/** The id of the control for a JSON pointer: one for each place in the document, also inside of steps. */
export const controlId = (pointer: string): string => `field-${pointer.slice(1).replaceAll('/', '-')}`;

/** A labelled control with the problems at and under its JSON pointer. */
export function PartField(props: {
  label: string;
  pointer: string;
  parts: EditorParts;
  hint?: string;
  children(aria: { id: string; 'aria-describedby': string }): ReactNode;
}) {
  const id = controlId(props.pointer);
  return (
    <div className="flex flex-col gap-1 text-sm">
      <label htmlFor={id} className="font-medium">
        {props.label}
      </label>
      {props.children({ id, 'aria-describedby': `${id}-problems` })}
      {props.hint === undefined ? null : <span className="text-xs text-wp-text-muted">{props.hint}</span>}
      <FieldProblems messages={props.parts.messagesUnder(props.pointer)} id={`${id}-problems`} />
    </div>
  );
}

export function TextPart(props: {
  label: string;
  pointer: string;
  parts: EditorParts;
  value: unknown;
  onChange(value: string): void;
  hint?: string;
  lines?: number;
  ltr?: boolean;
}) {
  const { value, onChange, lines, ltr, ...field } = props;
  return (
    <PartField {...field}>
      {(aria) => {
        const control = {
          ...aria,
          className: fieldClass,
          value: textOf(value),
          ...(ltr === true ? { dir: 'ltr' as const } : {}),
          onChange: (event: { target: { value: string } }) => {
            onChange(event.target.value);
          },
        };
        return lines === undefined ? <input {...control} /> : <textarea {...control} rows={lines} />;
      }}
    </PartField>
  );
}

/** A number; what is typed and is none is kept in the document, so that the service says what is wrong with it. */
export function NumberPart(props: {
  label: string;
  pointer: string;
  parts: EditorParts;
  value: unknown;
  min?: number;
  max?: number;
  /** False for a number with decimals. */
  whole?: boolean;
  placeholder?: string;
  onChange(value: number | undefined): void;
}) {
  const { value, min, max, whole, placeholder, onChange, ...field } = props;
  return (
    <PartField {...field}>
      {(aria) => (
        <input
          {...aria}
          type="number"
          min={min}
          max={max}
          step={whole === false ? 'any' : 1}
          className={`${fieldClass} w-28`}
          {...(placeholder === undefined ? {} : { placeholder })}
          value={typeof value === 'number' ? value : ''}
          onChange={(event) => {
            onChange(event.target.value === '' ? undefined : Number(event.target.value));
          }}
        />
      )}
    </PartField>
  );
}

/** One of a few words; a word that is not among them is shown as it is and kept. */
export function ChoicePart(props: {
  label: string;
  pointer: string;
  parts: EditorParts;
  value: unknown;
  options: readonly { value: string; label: string }[];
  /** The label of no choice. */
  empty?: string;
  hint?: string;
  onChange(value: string): void;
}) {
  const { value, options, empty, onChange, ...field } = props;
  const chosen = textOf(value);
  return (
    <PartField {...field}>
      {(aria) => (
        <select
          {...aria}
          className={`${fieldClass} self-start`}
          value={chosen}
          onChange={(event) => {
            onChange(event.target.value);
          }}
        >
          {empty === undefined ? null : <option value="">{empty}</option>}
          {chosen === '' || options.some((option) => option.value === chosen) ? null : (
            <option value={chosen}>{chosen}</option>
          )}
          {options.map((option) => (
            <option key={option.value} value={option.value}>
              {option.label}
            </option>
          ))}
        </select>
      )}
    </PartField>
  );
}

/** Some of a few words, in their usual order; words that are not among them are kept. */
export function WordsPart(props: {
  label: string;
  pointer: string;
  parts: EditorParts;
  value: unknown;
  options: readonly { value: string; label: string }[];
  onChange(value: string[]): void;
}) {
  const legendId = useId();
  const chosen = Array.isArray(props.value) ? (props.value as string[]) : [];
  return (
    <fieldset className="flex flex-col gap-1 text-sm" aria-labelledby={legendId} id={controlId(props.pointer)}>
      <legend id={legendId} className="font-medium">
        {props.label}
      </legend>
      <div className="flex flex-wrap gap-3">
        {props.options.map((option) => (
          <label key={option.value} className="flex items-center gap-1">
            <input
              type="checkbox"
              checked={chosen.includes(option.value)}
              onChange={(event) => {
                props.onChange(
                  event.target.checked ? [...chosen, option.value] : chosen.filter((word) => word !== option.value),
                );
              }}
            />
            {option.label}
          </label>
        ))}
      </div>
      <FieldProblems messages={props.parts.messagesUnder(props.pointer)} />
    </fieldset>
  );
}

/** What the editor has no form for: shown as it is in the document, and kept word for word. */
export function KeptAsItIs(props: { value: unknown }) {
  const t = useT('app');
  return (
    <div className="flex flex-col gap-1 text-sm" data-testid="kept">
      <p className="text-wp-text-muted">{t('config.automations.kept')}</p>
      <pre dir="ltr" className="max-h-64 overflow-auto rounded border border-wp-border p-2 text-xs">
        {JSON.stringify(props.value, null, 2)}
      </pre>
    </div>
  );
}
