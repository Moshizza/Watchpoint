import * as RadixTabs from '@radix-ui/react-tabs';
import { useCulture } from '@watchpoint/i18n';
import type { ComponentProps, ReactNode } from 'react';
import { cn, focusRing } from '../utils.ts';

/** Parts of one page, one at a time: `Tabs` around `TabList` with its `Tab`s and a `TabPanel` for each. */
export function Tabs(props: ComponentProps<typeof RadixTabs.Root>) {
  const { dir } = useCulture();
  return <RadixTabs.Root dir={dir} {...props} />;
}

export function TabList({ label, className, children }: { label: string; className?: string; children: ReactNode }) {
  return (
    <RadixTabs.List aria-label={label} className={cn('flex flex-wrap gap-1 border-b border-wp-border', className)}>
      {children}
    </RadixTabs.List>
  );
}

export function Tab({ className, ...rest }: ComponentProps<typeof RadixTabs.Trigger>) {
  return (
    <RadixTabs.Trigger
      className={cn(
        '-mb-px inline-flex min-h-10.5 cursor-pointer items-center gap-2 border-b-3 border-transparent px-3 text-sm font-semibold text-wp-text-muted',
        'enabled:hover:text-wp-text data-[state=active]:border-wp-accent data-[state=active]:text-wp-text disabled:cursor-not-allowed disabled:opacity-50',
        focusRing,
        className,
      )}
      {...rest}
    />
  );
}

export function TabPanel({ className, ...rest }: ComponentProps<typeof RadixTabs.Content>) {
  return <RadixTabs.Content className={cn('pt-4', focusRing, className)} {...rest} />;
}
