import { useInfiniteQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import type { ReactNode } from 'react';
import { Button } from './forms.tsx';

/** As many lines as the portal gives at once. */
const pageSize = 100;

/** A list of the portal, page by page; `next` says from the last line where the next page starts. */
export function usePages<Line, From>(
  key: readonly unknown[],
  read: (from: From | undefined) => Promise<Line[]>,
  next: (last: Line) => From,
) {
  return useInfiniteQuery({
    queryKey: key,
    initialPageParam: undefined as From | undefined,
    queryFn: ({ pageParam }) => read(pageParam as From | undefined),
    getNextPageParam: (page) => {
      const last = page.at(-1);
      return page.length === pageSize && last !== undefined ? next(last) : undefined;
    },
  });
}

export function More({
  pages,
}: {
  pages: { hasNextPage: boolean; isFetchingNextPage: boolean; fetchNextPage: () => Promise<unknown> };
}) {
  const t = useT();
  return (
    pages.hasNextPage && (
      <Button look="quiet" disabled={pages.isFetchingNextPage} onClick={() => void pages.fetchNextPage()}>
        {t('frame.more')}
      </Button>
    )
  );
}

/** A table that scrolls by itself on a narrow screen, also with the keyboard. */
export function Table({
  label,
  columns,
  children,
}: {
  label: string;
  columns: readonly string[];
  children: ReactNode;
}) {
  return (
    // eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex -- without it, nobody can scroll here with the keyboard
    <div role="region" aria-label={label} tabIndex={0} className="overflow-x-auto">
      <table className="w-full text-start">
        <thead>
          <tr className="border-b border-wp-border">
            {columns.map((column) => (
              <th key={column} scope="col" className="p-2 text-start">
                {column}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>{children}</tbody>
      </table>
    </div>
  );
}

export function Row({ cells }: { cells: readonly ReactNode[] }) {
  return (
    <tr className="border-b border-wp-border">
      {cells.map((cell, column) => (
        <td key={column} className="p-2 align-top">
          {cell}
        </td>
      ))}
    </tr>
  );
}

/** Names and values, one under the other. What has no value is left out. */
export function Facts({ facts }: { facts: readonly (readonly [string, ReactNode])[] }) {
  return (
    <dl className="grid grid-cols-1 gap-x-6 gap-y-2 sm:grid-cols-[max-content_1fr]">
      {facts
        .filter(([, value]) => value !== null && value !== undefined && value !== '')
        .map(([name, value]) => (
          <div key={name} className="contents">
            <dt className="text-wp-text-muted">{name}</dt>
            <dd>{value}</dd>
          </div>
        ))}
    </dl>
  );
}
