import type { ComponentProps } from 'react';
import { cn } from '../utils.ts';

export interface TableProps extends ComponentProps<'table'> {
  /** Lower rows, for a table beside other things. */
  dense?: boolean;
}

/**
 * A short table with plain `thead`, `tbody`, `tr`, `th` and `td` inside. A column of values that are compared (numbers, times) has
 * `className="text-end"`. For long lists, sorting and selection: `DataGrid`.
 */
export function Table({ dense = false, className, ...rest }: TableProps) {
  return (
    // Wide tables scroll by themselves, not the page.
    <div className={cn('w-full overflow-x-auto', className)}>
      <table
        className={cn(
          'w-full border-collapse text-sm',
          '[&_th]:px-3 [&_th]:py-2 [&_th]:text-start [&_th]:font-semibold [&_th]:text-wp-text-muted [&_th.text-end]:text-end',
          '[&_td]:px-3 [&_td]:py-1 [&_tbody_tr]:border-t [&_tbody_tr]:border-wp-border',
          '[&_tbody_tr[aria-selected=true]]:bg-wp-selected',
          dense ? '[&_td]:h-9' : '[&_td]:h-(--wp-row)',
        )}
        {...rest}
      />
    </div>
  );
}
