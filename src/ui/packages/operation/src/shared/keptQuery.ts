import { ApiError } from '@watchpoint/api-client';
import type { UseQueryResult } from '@tanstack/react-query';

/** What a page may show of a query (spec UIO §6.1). */
export interface KeptQuery<TData> {
  /** The data that may be on screen; undefined when there is none or it may no longer be shown. */
  data: TData | undefined;
  /** Why there is no data. */
  error: ApiError | null;
  /** The last refetch failed: `data` is from before and must be marked stale. */
  outdated: boolean;
  isPending: boolean;
}

/**
 * The failure says nothing about the object itself: the server is starting or unreachable, or did not answer in time.
 * Anything else (not found, signed out, access taken away) does.
 */
export function isTransient(error: unknown): boolean {
  return !(error instanceof ApiError) || error.status >= 500 || error.status === 408;
}

/**
 * Keeps data that was already loaded when a refetch fails for a transient reason, marked as outdated; every other failure
 * takes it off the screen. Use it instead of testing `isError` before `data`, which replaces a good page with an error.
 */
export function keptQuery<TData>(
  query: Pick<UseQueryResult<TData, ApiError>, 'data' | 'error' | 'isPending'>,
): KeptQuery<TData> {
  const { data, error, isPending } = query;
  if (error === null) {
    return { data, error: null, outdated: false, isPending };
  }
  return data !== undefined && isTransient(error)
    ? { data, error: null, outdated: true, isPending }
    : { data: undefined, error, outdated: false, isPending };
}

/** {@link keptQuery} for every result of `useQueries` (its `combine`), whose errors have no type of their own. */
export function keptQueries<TData>(results: readonly UseQueryResult<TData>[]): KeptQuery<TData>[] {
  return results.map((result) => keptQuery(result as UseQueryResult<TData, ApiError>));
}
