import { useT } from '@watchpoint/i18n';
import { useId, type ReactNode } from 'react';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';

export interface FieldAria {
  id: string;
  'aria-invalid': boolean;
  'aria-describedby': string;
}

/** A labelled input with its hint and problems. */
export function Field(props: {
  label: string;
  hint?: string;
  id?: string;
  messages?: readonly string[];
  children(aria: FieldAria): ReactNode;
}) {
  const own = useId();
  const id = props.id ?? own;
  const messages = props.messages ?? [];
  return (
    <div className="flex flex-col gap-1 text-sm">
      <label htmlFor={id} className="font-medium">
        {props.label}
      </label>
      {props.children({ id, 'aria-invalid': messages.length > 0, 'aria-describedby': `${id}-hint ${id}-problems` })}
      {props.hint === undefined ? null : (
        <span id={`${id}-hint`} className="text-xs text-wp-text-muted">
          {props.hint}
        </span>
      )}
      <FieldProblems messages={messages} id={`${id}-problems`} />
    </div>
  );
}

/** A time zone; none = that of the site. */
export function ZoneSelect(props: FieldAria & { value: string; onChange(zone: string | undefined): void }) {
  const t = useT('app');
  const { value, onChange, ...aria } = props;
  const zones = Intl.supportedValuesOf('timeZone');
  return (
    <select
      {...aria}
      className={fieldClass}
      value={value}
      onChange={(event) => {
        onChange(event.target.value === '' ? undefined : event.target.value);
      }}
    >
      <option value="">{t('config.notifications.rosters.siteTimeZone')}</option>
      {(value === '' || zones.includes(value) ? zones : [value, ...zones]).map((name) => (
        <option key={name} value={name}>
          {name}
        </option>
      ))}
    </select>
  );
}
