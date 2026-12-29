import type { ApiClient } from './client.ts';

/** One page of a list (spec API §5.3). */
export interface PageOf<T> {
  items: T[];
  /** Where the next page begins; none on the last one. */
  nextCursor?: string | null;
}

/** The most entries one page can have (`PageRequest.MaxLimit`). */
export const largestPage = 1000;

/**
 * A list read to its end, page after page: for a choice or a check that needs all of it. A list that is only looked at is
 * read as far as somebody scrolls, and one that can be very long is searched on the server.
 */
export async function readWhole<T>(
  api: Pick<ApiClient, 'request'>,
  path: string,
  query: Readonly<Record<string, string | number | boolean | undefined>> = {},
): Promise<T[]> {
  const items: T[] = [];
  const seen = new Set<string>();
  for (let cursor: string | undefined; ;) {
    const params = new URLSearchParams();
    for (const [name, value] of Object.entries({ ...query, limit: largestPage, cursor })) {
      if (value !== undefined) {
        params.set(name, String(value));
      }
    }
    const page = (await api.request('GET', `${path}?${params.toString()}`)) as PageOf<T>;
    for (const item of page.items) {
      items.push(item);
    }
    const next = page.nextCursor ?? undefined;
    if (next === undefined) {
      return items;
    }
    // Otherwise a server that gives the same page again would keep this going for ever.
    if (seen.has(next)) {
      throw new Error(`${path} gives the same page again`);
    }
    seen.add(next);
    cursor = next;
  }
}
