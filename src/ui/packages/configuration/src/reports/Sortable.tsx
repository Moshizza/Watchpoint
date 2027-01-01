import { useT } from '@watchpoint/i18n';
import { Button, IconButton } from '@watchpoint/ui';
import { ArrowDown, ArrowUp, GripVertical, Trash2 } from 'lucide-react';
import { useState, type ReactNode } from 'react';
import { moved } from '../alarms/RuleSections.tsx';

/**
 * An ordered list whose items are moved by dragging their handle, with Alt+↑/Alt+↓ on it, or with the buttons (UIF §9
 * does the same for the steps of a procedure). A move is announced.
 */
export function Sortable<T>(props: {
  items: readonly T[];
  onChange: (items: T[]) => void;
  /** The name of an item, for its handle and the announcement. */
  nameOf: (item: T, index: number) => string;
  keyOf: (item: T, index: number) => string;
  disabled: boolean;
  testId: string;
  /** Beside the handle. */
  head?: (item: T, index: number) => ReactNode;
  children?: (item: T, index: number) => ReactNode;
}) {
  const t = useT('app');
  const { items, disabled } = props;
  const [dragging, setDragging] = useState<number | undefined>(undefined);
  const [announcement, setAnnouncement] = useState('');
  const move = (from: number, to: number) => {
    const item = items[from];
    if (item === undefined || to < 0 || to >= items.length || from === to) {
      return;
    }
    props.onChange(moved(items, from, to));
    setAnnouncement(
      t('config.alarms.procedures.moved', { step: props.nameOf(item, from), position: to + 1, count: items.length }),
    );
  };
  return (
    <div data-testid={props.testId}>
      <p className="sr-only" role="status" aria-live="polite">
        {announcement}
      </p>
      <ol className="flex flex-col gap-2">
        {items.map((item, index) => {
          const name = props.nameOf(item, index);
          return (
            // Dropping is the pointer shortcut; the keys of the handle and the buttons do the same.
            // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions
            <li
              key={props.keyOf(item, index)}
              data-testid={`${props.testId}-${props.keyOf(item, index)}`}
              className="flex flex-col gap-2 rounded border border-wp-border bg-wp-surface-raised p-3"
              onDragOver={(event) => {
                if (dragging !== undefined) {
                  event.preventDefault();
                }
              }}
              onDrop={(event) => {
                if (dragging !== undefined) {
                  event.preventDefault();
                  // Not also a move in the list around this one.
                  event.stopPropagation();
                  move(dragging, index);
                  setDragging(undefined);
                }
              }}
            >
              <div className="flex flex-wrap items-center gap-2">
                <Button
                  size="sm"
                  icon={<GripVertical aria-hidden="true" />}
                  draggable={!disabled}
                  disabled={disabled}
                  className="cursor-grab! px-2! tabular-nums"
                  aria-label={t('config.reports.handle', { name, position: index + 1 })}
                  onDragStart={(event) => {
                    event.stopPropagation();
                    event.dataTransfer.effectAllowed = 'move';
                    setDragging(index);
                  }}
                  onDragEnd={() => {
                    setDragging(undefined);
                  }}
                  onKeyDown={(event) => {
                    if (event.altKey && (event.key === 'ArrowUp' || event.key === 'ArrowDown')) {
                      event.preventDefault();
                      move(index, event.key === 'ArrowUp' ? index - 1 : index + 1);
                    }
                  }}
                >
                  {index + 1}
                </Button>
                {props.head?.(item, index)}
                <span className="flex-1" />
                <IconButton
                  variant="quiet"
                  label={t('config.reports.moveUp', { name })}
                  size="sm"
                  disabled={disabled || index === 0}

                  onClick={() => {
                    move(index, index - 1);
                  }}
                >
                  <ArrowUp aria-hidden="true" />
                </IconButton>
                <IconButton
                  variant="quiet"
                  label={t('config.reports.moveDown', { name })}
                  size="sm"
                  disabled={disabled || index === items.length - 1}

                  onClick={() => {
                    move(index, index + 1);
                  }}
                >
                  <ArrowDown aria-hidden="true" />
                </IconButton>
                <IconButton
                  variant="quiet"
                  label={t('config.reports.remove', { name })}
                  size="sm"
                  disabled={disabled}

                  onClick={() => {
                    props.onChange(items.filter((_, at) => at !== index));
                  }}
                >
                  <Trash2 aria-hidden="true" />
                </IconButton>
              </div>
              {props.children?.(item, index)}
            </li>
          );
        })}
      </ol>
    </div>
  );
}
