import * as RadixTooltip from '@radix-ui/react-tooltip';
import { useCulture } from '@watchpoint/i18n';
import type { ReactElement, ReactNode } from 'react';

/** A few words on what something is, when the mouse rests on it or it has the focus. Never the only place where something is said. */
export function Tooltip({ text, children }: { text: ReactNode; children: ReactElement }) {
  const { dir } = useCulture();
  return (
    <RadixTooltip.Provider delayDuration={500}>
      <RadixTooltip.Root>
        <RadixTooltip.Trigger
          asChild
          onFocus={(event) => {
            // A closed dialog gives the focus back: after the mouse, that is no wish to read this.
            if (!event.currentTarget.matches(':focus-visible')) {
              event.preventDefault();
            }
          }}
        >
          {children}
        </RadixTooltip.Trigger>
        <RadixTooltip.Portal>
          <RadixTooltip.Content
            dir={dir}
            sideOffset={6}
            collisionPadding={8}
            className="z-60 max-w-xs rounded bg-wp-text px-2.5 py-1.5 text-xs font-medium text-wp-bg shadow-lg"
          >
            {text}
          </RadixTooltip.Content>
        </RadixTooltip.Portal>
      </RadixTooltip.Root>
    </RadixTooltip.Provider>
  );
}
