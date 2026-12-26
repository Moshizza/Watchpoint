import { cn } from '@watchpoint/ui';

export type Look = 'good' | 'look' | 'bad' | 'plain';

/** A state as a word with a colour; the word alone says it all. */
export function Badge({ look, children }: { look: Look; children: string }) {
  return (
    <span
      className={cn(
        'inline-block rounded-full border px-2.5 py-0.5 text-sm font-medium whitespace-nowrap',
        look === 'good' && 'border-wp-state-normal bg-wp-state-normal-bg text-wp-state-normal-fg',
        look === 'look' && 'border-wp-state-warning bg-wp-state-warning-bg text-wp-state-warning-fg',
        look === 'bad' && 'border-wp-state-alarm bg-wp-state-alarm-bg text-wp-state-alarm-fg',
        look === 'plain' && 'border-wp-border bg-wp-surface text-wp-text',
      )}
    >
      {children}
    </span>
  );
}
