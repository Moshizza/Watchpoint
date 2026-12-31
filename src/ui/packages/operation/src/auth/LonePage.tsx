import { cn } from '@watchpoint/ui';
import type { ReactNode } from 'react';

/** The card of a page that has no frame around it. */
export const loneCard = 'w-full max-w-sm rounded-lg bg-wp-frame p-6 shadow-over ring-1 ring-wp-frame-border';

/** A page before the frame: sign-in, maintenance, connecting. One card in the middle of the ground. */
export function LonePage(props: { children: ReactNode; testId?: string; className?: string }) {
  return (
    <main
      data-testid={props.testId}
      className="flex min-h-screen items-center justify-center p-4 text-wp-text [background:var(--wp-ground)]"
    >
      <div className={cn(loneCard, 'flex flex-col gap-4', props.className)}>{props.children}</div>
    </main>
  );
}
