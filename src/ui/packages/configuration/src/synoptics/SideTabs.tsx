import { useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { useId, useRef, useState, type KeyboardEvent, type ReactNode } from 'react';

const parts = ['elements', 'devices', 'symbols', 'layers'] as const;
type Part = (typeof parts)[number];
const isPart = (value: unknown): value is Part => parts.some((part) => part === value);

export const sideKey = (userId: string) => `config.synoptics.side.${userId}`;

/** The parts of the panel beside the drawing, one at a time; the one of last time is kept for the person at this workstation. */
export function SideTabs(props: Readonly<Record<Part, ReactNode>>) {
  const t = useT('app');
  const { platform, auth } = useOperation();
  const key = sideKey(auth.session?.user?.id ?? 'anonymous');
  const [part, setPart] = useState<Part>(() => {
    const kept = platform.storage.get(key);
    return isPart(kept) ? kept : 'elements';
  });
  const id = useId();
  const tabs = useRef(new Map<Part, HTMLButtonElement | null>());
  const show = (next: Part) => {
    setPart(next);
    platform.storage.set(key, next);
  };
  const move = (event: KeyboardEvent<HTMLButtonElement>) => {
    // To the end of the line in the direction of the language.
    const on = getComputedStyle(event.currentTarget).direction === 'rtl' ? 'ArrowLeft' : 'ArrowRight';
    const at = parts.indexOf(part);
    const last = parts.length - 1;
    const to =
      event.key === 'Home'
        ? 0
        : event.key === 'End'
          ? last
          : event.key === 'ArrowLeft' || event.key === 'ArrowRight'
            ? (at + (event.key === on ? 1 : last)) % parts.length
            : undefined;
    const next = to === undefined ? undefined : parts[to];
    if (next !== undefined) {
      event.preventDefault();
      show(next);
      tabs.current.get(next)?.focus();
    }
  };
  return (
    <>
      <div role="tablist" aria-label={t('config.synoptics.side')} className="flex gap-1 border-b border-wp-border">
        {parts.map((one) => (
          <button
            key={one}
            ref={(element) => {
              tabs.current.set(one, element);
            }}
            type="button"
            role="tab"
            id={`${id}-${one}`}
            aria-selected={one === part}
            aria-controls={`${id}-panel`}
            tabIndex={one === part ? 0 : -1}
            className={`px-2 py-1 ${one === part ? 'border-b-2 border-wp-accent font-medium' : 'text-wp-text-muted'}`}
            onClick={() => {
              show(one);
            }}
            onKeyDown={move}
          >
            {t(`config.synoptics.parts.${one}`)}
          </button>
        ))}
      </div>
      <div
        role="tabpanel"
        id={`${id}-panel`}
        aria-labelledby={`${id}-${part}`}
        className="flex min-h-0 flex-1 flex-col gap-3 overflow-auto"
      >
        {props[part]}
      </div>
    </>
  );
}
