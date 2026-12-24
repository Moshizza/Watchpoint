import { useInfiniteQuery, type InfiniteData } from '@tanstack/react-query';
import type { ApiError } from '@watchpoint/api-client';
import { useApiClient, useApiMutation, useApiQuery } from '@watchpoint/api-client/react';
import { useLiveSubscription } from '@watchpoint/live';
import { useCallback, useRef, useState } from 'react';
import { keptQuery } from '../shared/keptQuery.ts';
import { decodeEventLiveItem, type JournalEventDto } from './model.ts';

/** Rows kept in live mode (the snapshot is 200; older rows fall off). */
export const liveLimit = 500;

function newestFirst(a: JournalEventDto, b: JournalEventDto): number {
  return b.receivedTime.localeCompare(a.receivedTime);
}

/** Adds `incoming` (any order) to `current` (newest first), dropping duplicate ids, keeping {@link liveLimit} rows. */
function merge(current: readonly JournalEventDto[], incoming: readonly JournalEventDto[]): JournalEventDto[] {
  const seen = new Set(current.map((e) => e.id));
  const fresh = incoming.filter((e) => !seen.has(e.id));
  return [...fresh, ...current].sort(newestFirst).slice(0, liveLimit);
}

/**
 * Live mode of the journal (UIO §11): the `events` topic with the given filter, newest on top. While paused, new events
 * are buffered and counted; resuming shows them.
 */
export function useLiveEvents(filter: Record<string, unknown> | undefined) {
  const [events, setEvents] = useState<JournalEventDto[]>([]);
  const [ready, setReady] = useState(false);
  const [paused, setPaused] = useState(false);
  const [newCount, setNewCount] = useState(0);
  const pausedRef = useRef(false);
  const buffer = useRef<JournalEventDto[]>([]);
  const chunks = useRef<JournalEventDto[]>([]);

  useLiveSubscription<JournalEventDto, JournalEventDto>('events', filter, {
    onSnapshot: (items, _sequence, complete) => {
      chunks.current.push(...items);
      if (complete) {
        // A snapshot replaces the list (first subscribe, filter change, reconnect).
        const snapshot = chunks.current;
        chunks.current = [];
        setEvents(merge([], snapshot));
        setReady(true);
      }
    },
    onDelta: (event) => {
      if (pausedRef.current) {
        if (!buffer.current.some((e) => e.id === event.id)) {
          buffer.current.push(event);
          setNewCount(buffer.current.length);
        }
      } else {
        setEvents((current) => merge(current, [event]));
      }
    },
    onResync: () => {
      chunks.current = [];
      setReady(false);
      setEvents([]);
    },
    decodeSnapshotItem: decodeEventLiveItem,
    decodeDeltaItem: decodeEventLiveItem,
  });

  const pause = useCallback(() => {
    pausedRef.current = true;
    setPaused(true);
  }, []);
  const resume = useCallback(() => {
    pausedRef.current = false;
    setPaused(false);
    const pending = buffer.current;
    buffer.current = [];
    setNewCount(0);
    setEvents((current) => merge(current, pending));
  }, []);
  return { events, ready, paused, newCount, pause, resume };
}

interface EventPage {
  items: JournalEventDto[];
  nextCursor: string | null;
}

/** History mode (UIO §11): `GET /api/v1/events` with the time range and filters, cursor paging. */
export function useEventHistory(query: Record<string, string> | undefined) {
  const api = useApiClient();
  const list = useInfiniteQuery<EventPage, ApiError>({
    queryKey: ['/api/v1/events', query],
    enabled: query !== undefined,
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor,
    queryFn: async ({ pageParam }) => {
      const get = api.GET as unknown as (p: string, init: unknown) => Promise<{ data: unknown }>;
      const params = { query: { ...query, ...(pageParam === null ? {} : { cursor: pageParam }) } };
      return (await get('/api/v1/events', { params })).data as EventPage;
    },
  });
  const kept = keptQuery<InfiniteData<EventPage>>(list);
  return {
    ...kept,
    // A list that was taken off the screen has no next page to offer.
    hasNextPage: kept.data !== undefined && list.hasNextPage,
    isFetchingNextPage: list.isFetchingNextPage,
    fetchNextPage: list.fetchNextPage,
  };
}

export interface JobStatus {
  jobId: string;
  status: 'running' | 'succeeded' | 'failed' | 'cancelled';
  progress: number;
  error?: { code: string } | null;
}

/** `POST /api/v1/events/export` then the job until it ends (API §5.6). */
export function useEventExport() {
  const start = useApiMutation<JobStatus>('POST', '/api/v1/events/export');
  const jobId = start.data?.jobId;
  const job = useApiQuery<JobStatus>(
    '/api/v1/jobs/{id}',
    { path: { id: jobId } },
    {
      enabled: jobId !== undefined,
      refetchInterval: (q) => (q.state.data === undefined || q.state.data.status === 'running' ? 1000 : false),
    },
  );
  return { start, job: jobId === undefined ? undefined : (job.data ?? start.data) };
}

/** Fetches the export file with the caller's token and hands it to the browser as a download. */
export function useDownloadExport() {
  const api = useApiClient();
  return useCallback(
    async (jobId: string, format: string) => {
      const get = api.GET as unknown as (p: string, init: unknown) => Promise<{ data: unknown }>;
      const { data } = await get('/api/v1/events/export/{jobId}/file', {
        params: { path: { jobId } },
        parseAs: 'blob',
      });
      const url = URL.createObjectURL(data as Blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = `events.${format}`;
      link.click();
      setTimeout(() => URL.revokeObjectURL(url), 60_000);
    },
    [api],
  );
}

/** `POST /api/v1/events/notes` (UIO §11 operator notes). */
export function useAddNote() {
  return useApiMutation<{ id: string }>('POST', '/api/v1/events/notes');
}
