import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { MoreFound } from '../shared/MoreFound.tsx';

export interface Named {
  readonly id: string;
  readonly name: string;
}

/** The most matches offered at once. */
const offered = 8;

/** Search within the plan (spec SYN §7.3): what is chosen is centred and pulses. */
export function PlanSearch(props: { entries: readonly Named[]; onChoose: (id: string) => void; onClose: () => void }) {
  const t = useT('app');
  const [text, setText] = useState('');
  const wanted = text.trim().toLocaleLowerCase();
  const matching = wanted === '' ? [] : props.entries.filter((e) => e.name.toLocaleLowerCase().includes(wanted));
  const found = matching.slice(0, offered);
  return (
    <form
      role="search"
      className="relative flex items-center gap-1"
      onSubmit={(event) => {
        event.preventDefault();
        if (found[0] !== undefined) {
          props.onChoose(found[0].id);
        }
      }}
    >
      <input
        // Opened by its key: what is typed next is meant for it.
        ref={(input) => input?.focus()}
        type="search"
        className="rounded border border-wp-border bg-wp-surface px-2 py-1"
        aria-label={t('synoptics.search')}
        value={text}
        onKeyDown={(event) => {
          if (event.key === 'Escape') {
            props.onClose();
          }
        }}
        onChange={(event) => {
          setText(event.target.value);
        }}
      />
      {wanted === '' ? null : (
        <ul className="absolute start-0 top-full z-20 w-60 rounded border border-wp-border bg-wp-surface shadow-lg">
          {found.length === 0 ? (
            <li className="px-2 py-1 text-wp-text-muted">{t('synoptics.noMatch')}</li>
          ) : (
            found.map((entry) => (
              <li key={entry.id}>
                <button
                  type="button"
                  className="block w-full px-2 py-1 text-start hover:bg-wp-surface-raised"
                  onClick={() => {
                    props.onChoose(entry.id);
                  }}
                >
                  {entry.name}
                </button>
              </li>
            ))
          )}
          <li>
            <MoreFound more={matching.length > found.length} />
          </li>
        </ul>
      )}
    </form>
  );
}
