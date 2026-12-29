import { X } from 'lucide-react';
import { useId, useState } from 'react';
import { MoreFound } from '../shared/MoreFound.tsx';
import { input } from './parts.tsx';
import { useReportText } from './text.ts';

export interface PickItem {
  id: string;
  name: string;
  /** A word beside the name, e.g. what kind of recipient it is. */
  note?: string | undefined;
  disabled?: boolean;
}

/** Chosen items with a search for more: the chosen ones stay in view, the found ones appear while the field is used. */
export function PickMany(props: {
  label: string;
  testId: string;
  chosen: readonly PickItem[];
  found: readonly PickItem[];
  /** There are more than those found: the list says so. */
  more: boolean;
  text: string;
  onText: (text: string) => void;
  onAdd: (id: string) => void;
  onRemove: (id: string) => void;
  /** Shown when nothing is chosen. */
  none?: string;
  max: number;
}) {
  const { t } = useReportText();
  const id = useId();
  const [open, setOpen] = useState(false);
  const left = props.found.filter((item) => !props.chosen.some((c) => c.id === item.id));
  return (
    // The list closes when the focus leaves the whole group, not only the field.
    // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions -- the group listens for its own fields.
    <div
      role="group"
      aria-labelledby={`${id}-label`}
      className="flex max-w-xl flex-col gap-1"
      data-testid={props.testId}
      onBlur={(event) => {
        if (!event.currentTarget.contains(event.relatedTarget)) {
          setOpen(false);
        }
      }}
    >
      <label id={`${id}-label`} htmlFor={id} className="text-xs">
        {props.label}
      </label>
      {props.chosen.length === 0 && props.none !== undefined ? (
        <span className="text-sm text-wp-text-muted">{props.none}</span>
      ) : null}
      <ul className="flex flex-wrap gap-1">
        {props.chosen.map((item) => (
          <li key={item.id} className="flex items-center gap-1 rounded bg-wp-surface-raised px-2 py-0.5 text-sm">
            <span>{item.name}</span>
            {item.note === undefined ? null : <span className="text-xs text-wp-text-muted">{item.note}</span>}
            <button
              type="button"
              aria-label={t('reportPages.remove', { name: item.name })}
              className="cursor-pointer"
              onClick={() => props.onRemove(item.id)}
            >
              <X className="h-3 w-3" aria-hidden="true" />
            </button>
          </li>
        ))}
      </ul>
      <input
        id={id}
        type="search"
        autoComplete="off"
        className={input}
        placeholder={t('reportPages.search')}
        disabled={props.chosen.length >= props.max}
        value={props.text}
        onFocus={() => setOpen(true)}
        onChange={(event) => {
          setOpen(true);
          props.onText(event.target.value);
        }}
      />
      {open ? (
        <ul className="max-h-48 overflow-y-auto rounded border border-wp-border">
          {left.length === 0 ? (
            <li className="px-2 py-1 text-sm text-wp-text-muted">{t('reportPages.nothingFound')}</li>
          ) : (
            left.map((item) => (
              <li key={item.id}>
                <button
                  type="button"
                  disabled={item.disabled === true}
                  className="flex w-full cursor-pointer items-center justify-between gap-2 px-2 py-1 text-start text-sm hover:bg-wp-surface-raised disabled:cursor-not-allowed disabled:opacity-50"
                  onClick={() => props.onAdd(item.id)}
                >
                  <span>{item.name}</span>
                  {item.note === undefined ? null : <span className="text-xs text-wp-text-muted">{item.note}</span>}
                </button>
              </li>
            ))
          )}
          <li>
            <MoreFound more={props.more} />
          </li>
        </ul>
      ) : null}
    </div>
  );
}
