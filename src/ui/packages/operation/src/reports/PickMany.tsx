import { BareButton, Field, IconButton, TextInput, useKeptFocus } from '@watchpoint/ui';
import { X } from 'lucide-react';
import { useId, useState } from 'react';
import { MoreFound } from '../shared/MoreFound.tsx';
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
  const { group, returning, keep } = useKeptFocus<HTMLDivElement>();
  const left = props.found.filter((item) => !props.chosen.some((c) => c.id === item.id));
  return (
    // The list closes with a choice, and when the focus leaves the whole group, not only the field. It lies over what is below: the press of the
    // mouse that closes it must not move what was pressed.
    // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions -- the group listens for its own fields.
    <div
      ref={group}
      role="group"
      aria-labelledby={`${id}-label`}
      className="relative flex max-w-xl flex-col"
      data-testid={props.testId}
      onBlur={(event) => {
        if (!event.currentTarget.contains(event.relatedTarget)) {
          setOpen(false);
        }
      }}
    >
      <Field id={id} label={props.label}>
        {props.chosen.length === 0 && props.none !== undefined ? (
          <span className="text-sm text-wp-text-muted">{props.none}</span>
        ) : null}
        <ul className="flex flex-wrap gap-1.5 empty:hidden" data-chosen>
          {props.chosen.map((item, index) => (
            <li key={item.id} className="flex items-center gap-1 rounded-chip bg-wp-surface-raised ps-3 text-sm">
              <span>{item.name}</span>
              {item.note === undefined ? null : <span className="text-xs text-wp-text-muted">{item.note}</span>}
              <IconButton
                label={t('reportPages.remove', { name: item.name })}
                variant="quiet"
                size="sm"
                onClick={() => {
                  props.onRemove(item.id);
                  setOpen(false);
                  keep(index);
                }}
              >
                <X aria-hidden="true" />
              </IconButton>
            </li>
          ))}
        </ul>
        <TextInput
          type="search"
          autoComplete="off"
          placeholder={t('reportPages.search')}
          disabled={props.chosen.length >= props.max}
          value={props.text}
          onFocus={() => {
            if (!returning.current) {
              setOpen(true);
            }
          }}
          onClick={() => setOpen(true)}
          onKeyDown={(event) => {
            if (event.key === 'ArrowDown') {
              event.preventDefault();
              setOpen(true);
            }
          }}
          onChange={(event) => {
            setOpen(true);
            props.onText(event.target.value);
          }}
        />
      </Field>
      {open ? (
        <ul className="absolute inset-x-0 top-full z-20 mt-1 max-h-48 overflow-y-auto rounded border border-wp-control bg-wp-menu shadow-lg [backdrop-filter:var(--wp-blur)]">
          {left.length === 0 ? (
            <li className="px-3 py-2 text-sm text-wp-text-muted">{t('reportPages.nothingFound')}</li>
          ) : (
            left.map((item) => (
              <li key={item.id}>
                <BareButton
                  disabled={item.disabled === true}
                  className="flex min-h-9 w-full items-center justify-between gap-2 px-3 text-start text-sm -outline-offset-2 hover:bg-wp-surface-raised disabled:opacity-50"
                  onClick={() => {
                    props.onAdd(item.id);
                    setOpen(false);
                    keep();
                  }}
                >
                  <span>{item.name}</span>
                  {item.note === undefined ? null : <span className="text-xs text-wp-text-muted">{item.note}</span>}
                </BareButton>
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
