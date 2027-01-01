import { useT } from '@watchpoint/i18n';
import { MoreFound } from '@watchpoint/operation';
import { TextArea, TextInput } from '@watchpoint/ui';
import { useId, useRef, useState } from 'react';
import type { EditorParts } from '../forms/ObjectEditor.tsx';
import type { AutomationDocument } from './automationTypes.ts';
import type { StepNode } from './flow.ts';
import { PartField, textOf } from './parts.tsx';
import { completePlaceholder, openPlaceholder, placeholderNames } from './placeholders.ts';
import { useAutomationModel } from './queries.ts';

const shownAtMost = 12;

/**
 * A text in which placeholders can stand. After `{{` the names known at this step are offered, so that nobody has to know
 * them by heart; what is typed by hand is kept as it is, and the check of the draft says when a name does not exist.
 */
export function PlaceholderText(props: {
  label: string;
  pointer: string;
  parts: EditorParts;
  value: unknown;
  document: AutomationDocument;
  /** The step it belongs to; without one, only what is known at the start is offered. */
  step?: StepNode;
  onChange(value: string): void;
  hint?: string;
  lines?: number;
  ltr?: boolean;
}) {
  const { value, document, step, onChange, lines, ltr, ...field } = props;
  const t = useT('app');
  const { payloadOf } = useAutomationModel(document);
  const listId = useId();
  const control = useRef<HTMLInputElement | HTMLTextAreaElement | null>(null);
  const [caret, setCaret] = useState<number | undefined>(undefined);
  const [chosen, setChosen] = useState(0);
  const text = textOf(value);
  const open = caret === undefined ? undefined : openPlaceholder(text, caret);
  const typed = open?.typed.toLowerCase() ?? '';
  const matching =
    open === undefined
      ? []
      : placeholderNames(document, step, payloadOf).filter((name) => name.toLowerCase().includes(typed));
  const found = matching.slice(0, shownAtMost);
  const active = Math.min(chosen, found.length - 1);

  const take = (name: string) => {
    if (open === undefined || caret === undefined) {
      return;
    }
    const next = completePlaceholder(text, open.from, caret, name);
    onChange(next.text);
    setCaret(undefined);
    // After React has written the new text, which puts the caret at its end.
    requestAnimationFrame(() => {
      control.current?.setSelectionRange(next.caret, next.caret);
    });
  };
  const follow = () => {
    setCaret(control.current?.selectionStart ?? undefined);
    setChosen(0);
  };

  return (
    <PartField {...field}>
      {(aria) => {
        const all = {
          ...aria,
          value: text,
          autoComplete: 'off',
          'aria-autocomplete': 'list' as const,
          ...(found.length === 0
            ? {}
            : {
                'data-own-escape': true,
                'aria-controls': listId,
                'aria-activedescendant': `${listId}-${String(active)}`,
              }),
          ...(ltr === true ? { dir: 'ltr' as const } : {}),
          onChange: (event: { target: { value: string; selectionStart: number | null } }) => {
            onChange(event.target.value);
            setCaret(event.target.selectionStart ?? undefined);
            setChosen(0);
          },
          onClick: follow,
          onBlur: () => {
            setCaret(undefined);
          },
          onKeyDown: (event: React.KeyboardEvent) => {
            if (found.length === 0) {
              return;
            }
            const by = event.key === 'ArrowDown' ? 1 : event.key === 'ArrowUp' ? -1 : 0;
            if (by !== 0) {
              event.preventDefault();
              setChosen((active + by + found.length) % found.length);
            } else if (event.key === 'Enter' || event.key === 'Tab') {
              event.preventDefault();
              take(found[active] ?? '');
            } else if (event.key === 'Escape') {
              event.preventDefault();
              event.stopPropagation();
              setCaret(undefined);
            }
          },
        };
        return (
          <div className="relative flex flex-col">
            {lines === undefined ? (
              <TextInput
                size="sm"
                {...all}
                ref={(element) => {
                  control.current = element;
                }}
              />
            ) : (
              <TextArea
                {...all}
                rows={lines}
                ref={(element) => {
                  control.current = element;
                }}
              />
            )}
            {found.length === 0 ? null : (
              <div className="absolute start-0 top-full z-20 max-h-64 overflow-auto rounded border border-wp-control bg-wp-menu text-sm shadow-lg">
                <div id={listId} role="listbox" dir="ltr" aria-label={t('config.automations.placeholderList')}>
                  {found.map((name, index) => (
                    <div
                      key={name}
                      id={`${listId}-${String(index)}`}
                      role="option"
                      // The focus stays in the text: the list is moved through from there.
                      tabIndex={-1}
                      aria-selected={index === active}
                      className={`cursor-pointer flex min-h-8 items-center px-2.5 font-mono ${index === active ? 'bg-wp-selected' : ''}`}
                      // Before the field loses the focus.
                      onMouseDown={(event) => {
                        event.preventDefault();
                        take(name);
                      }}
                    >
                      {name}
                    </div>
                  ))}
                </div>
                <MoreFound more={matching.length > found.length} />
              </div>
            )}
          </div>
        );
      }}
    </PartField>
  );
}
