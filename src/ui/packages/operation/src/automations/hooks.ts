import { useInfiniteQuery, useQueryClient, type InfiniteData } from '@tanstack/react-query';
import type { ApiError } from '@watchpoint/api-client';
import { useApiClient, useApiMutation, useApiQuery } from '@watchpoint/api-client/react';
import { useT } from '@watchpoint/i18n';
import { useLiveCollection, useLiveSubscription } from '@watchpoint/live';
import { useCallback, useEffect, useRef } from 'react';
import { keptQuery } from '../shared/keptQuery.ts';
import {
  decodeRunItem,
  isOpen,
  type AutomationInfo,
  type AutomationRun,
  type AutomationTask,
  type RunDetail,
  type RunLiveItem,
} from './model.ts';

const runsPath = '/api/v1/automation-runs';
const runPath = '/api/v1/automation-runs/{id}';
const tasksPath = '/api/v1/automation-tasks';

/** The rows of the runs follow the log by up to a second, so what changed is read at once and until this many seconds after. */
const readAgain = 2;

/**
 * Reads these again after a change, at most once a second however many changes the live topics tell. What a person did
 * (`own`) is read at once, also in that second: an answer that was refused and then taken would otherwise stay on the page.
 */
function useReadAfterChange(paths: readonly string[], own = false): () => void {
  const client = useQueryClient();
  const pending = useRef<{ left: number; timer?: ReturnType<typeof setTimeout> | undefined }>({ left: 0 });
  const key = paths.join(' ');
  useEffect(() => {
    const at = pending.current;
    return () => {
      clearTimeout(at.timer);
      at.timer = undefined;
    };
  }, []);
  return useCallback(() => {
    const read = () => {
      for (const path of key.split(' ')) {
        void client.invalidateQueries({ queryKey: [path] });
      }
    };
    const wait = () => {
      pending.current.timer = setTimeout(() => {
        pending.current.timer = undefined;
        if (pending.current.left > 0) {
          pending.current.left -= 1;
          read();
          wait();
        }
      }, 1000);
    };
    pending.current.left = readAgain;
    const waiting = pending.current.timer !== undefined;
    if (own || !waiting) {
      read();
    }
    if (!waiting) {
      wait();
    }
  }, [client, key, own]);
}

export function useAutomations(enabled = true) {
  return keptQuery(useApiQuery<AutomationInfo[]>('/api/v1/automations', undefined, { staleTime: 60_000, enabled }));
}

/** The runs that are not over, as the topic `automationRuns` tells them; every change also reads the lists again. */
export function useLiveRuns(enabled = true) {
  const changed = useReadAfterChange([runsPath, runPath]);
  const live = useLiveCollection<RunLiveItem>('automationRuns', enabled ? {} : undefined, {
    key: (item) => item.id,
    decode: decodeRunItem,
    removes: (item) => item.status === 'ended',
  });
  const { items, ready } = live;
  useEffect(() => {
    if (ready) {
      changed();
    }
  }, [items, ready, changed]);
  return live;
}

type LiveRuns = ReturnType<typeof useLiveRuns>;

/** A run that is over by the live topic while its row still says otherwise: the row is on its way. */
const isBehind = (run: AutomationRun, live: LiveRuns) =>
  live.ready && isOpen(run.status) && live.items.get(run.id) === undefined;

/** The row, with the status that the live topic knows sooner. */
export function shownStatus(run: AutomationRun, live: LiveRuns): AutomationRun['status'] {
  const now = live.items.get(run.id)?.status;
  return now !== undefined && isOpen(run.status) && isOpen(now) ? (now as AutomationRun['status']) : run.status;
}

interface RunPage {
  readonly items: readonly AutomationRun[];
  readonly nextCursor: string | null;
}

export function useRuns(query: Readonly<Record<string, string>>, live: LiveRuns) {
  const api = useApiClient();
  const list = useInfiniteQuery<RunPage, ApiError>({
    queryKey: [runsPath, query],
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor,
    refetchInterval: ({ state }) =>
      state.data?.pages.some((page) => page.items.some((run) => isBehind(run, live))) === true ? 5000 : false,
    queryFn: async ({ pageParam }) => {
      const get = api.GET as unknown as (p: string, init: unknown) => Promise<{ data: unknown }>;
      const params = { query: { ...query, ...(pageParam === null ? {} : { cursor: pageParam }) } };
      return (await get(runsPath, { params })).data as RunPage;
    },
  });
  const kept = keptQuery<InfiniteData<RunPage>>(list);
  return {
    ...kept,
    runs: kept.data?.pages.flatMap((page) => page.items),
    hasNextPage: kept.data !== undefined && list.hasNextPage,
    isFetchingNextPage: list.isFetchingNextPage,
    fetchNextPage: list.fetchNextPage,
  };
}

export function useRun(id: string, live: LiveRuns) {
  return keptQuery(
    useApiQuery<RunDetail>(
      runPath,
      { path: { id } },
      {
        retry: false,
        refetchInterval: ({ state }) => (state.data !== undefined && isBehind(state.data.run, live) ? 5000 : false),
      },
    ),
  );
}

export function useRunControl(action: 'pause' | 'resume' | 'cancel') {
  const changed = useReadAfterChange([runsPath, runPath], true);
  return useApiMutation<undefined>('POST', `${runPath}/${action}`, { onSettled: changed });
}

/** Reads the questions again when the topic `automationTasks` says that one came or went. Once for the whole shell. */
export function useFollowTasks(enabled: boolean): void {
  const changed = useReadAfterChange([tasksPath]);
  useLiveSubscription('automationTasks', enabled ? {} : undefined, {
    onSnapshot: changed,
    onDelta: changed,
    onResync: () => undefined,
  });
}

export function useTasks(enabled: boolean) {
  return keptQuery(useApiQuery<AutomationTask[]>(tasksPath, undefined, { enabled }));
}

export function useAnswer() {
  const changed = useReadAfterChange([tasksPath, runsPath, runPath], true);
  return useApiMutation<undefined>('POST', `${tasksPath}/{run}/{number}/answer`, { onSettled: changed });
}

/** Why a run or a step did not succeed. Rows name a code without its details, so a text that needs them is not used. */
export function useReason(): (code: string) => string {
  const t = useT('app');
  const reasons = useT('errors');
  return useCallback(
    (code) => {
      if (code.startsWith('aut.identity.')) {
        return t('synoptics.automation.identity');
      }
      const text = reasons(code);
      return /[{⟦]/.test(text) ? t('automations.otherReason', { code }) : text;
    },
    [t, reasons],
  );
}
