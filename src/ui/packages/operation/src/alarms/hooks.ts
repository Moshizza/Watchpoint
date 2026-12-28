import { useInfiniteQuery, useQueryClient, type InfiniteData } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useApiClient, useApiMutation, useApiQuery } from '@watchpoint/api-client/react';
import { useCulture } from '@watchpoint/i18n';
import { useLiveSubscription } from '@watchpoint/live';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { Raw } from '../commands/model.ts';
import { keptQuery } from '../shared/keptQuery.ts';
import { decodeAlarm, pastAlarm, type AlarmItem, type HistoryAlarm } from './model.ts';
import type { Procedure, ProcedureAnswers } from './procedure.ts';

export interface LiveAlarms {
  /** Open alarms by id. */
  items: ReadonlyMap<string, AlarmItem>;
  ready: boolean;
  /** Bumped on every applied batch (a cheap dependency for memoised sorting). */
  version: number;
}

/** A hidden browser tab draws no frames, and an alarm must not wait for one: then the timer is first. */
const longestFrameMs = 250;

const nextFrame = (callback: () => void): (() => void) => {
  const frames = typeof requestAnimationFrame === 'function';
  const cancel = () => {
    clearTimeout(timer);
    if (frames) {
      cancelAnimationFrame(frame);
    }
  };
  const once = () => {
    cancel();
    callback();
  };
  const timer = setTimeout(once, frames ? longestFrameMs : 16);
  const frame = frames ? requestAnimationFrame(once) : 0;
  return cancel;
};

/**
 * The `alarms` topic (ALM §8) with the console filters: snapshot, then deltas applied once per frame so a burst of
 * changes over 10,000 alarms re-renders once (UIO §7 performance). A `removed` item leaves the list.
 */
export function useLiveAlarms(filter: Record<string, unknown> | undefined): LiveAlarms {
  const [state, setState] = useState<LiveAlarms>({ items: new Map(), ready: false, version: 0 });
  const snapshot = useRef(new Map<string, AlarmItem>());
  const queue = useRef<AlarmItem[]>([]);
  const cancel = useRef<(() => void) | undefined>(undefined);

  const flush = () => {
    cancel.current = undefined;
    const batch = queue.current;
    queue.current = [];
    if (batch.length === 0) {
      return;
    }
    setState((previous) => {
      const next = new Map(previous.items);
      for (const alarm of batch) {
        if (alarm.removed || alarm.state === 'closed') {
          next.delete(alarm.id);
        } else {
          next.set(alarm.id, alarm);
        }
      }
      return { items: next, ready: previous.ready, version: previous.version + 1 };
    });
  };

  useEffect(() => () => cancel.current?.(), []);

  useLiveSubscription<AlarmItem, AlarmItem>('alarms', filter, {
    onSnapshot: (items, _sequence, complete) => {
      for (const alarm of items) {
        if (!alarm.removed) {
          snapshot.current.set(alarm.id, alarm);
        }
      }
      if (complete) {
        const items = snapshot.current;
        snapshot.current = new Map();
        queue.current = [];
        cancel.current?.();
        cancel.current = undefined;
        setState((previous) => ({ items, ready: true, version: previous.version + 1 }));
      }
    },
    onDelta: (alarm) => {
      queue.current.push(alarm);
      cancel.current ??= nextFrame(flush);
    },
    onResync: () => {
      snapshot.current = new Map();
      queue.current = [];
      setState((previous) => ({ items: new Map(), ready: false, version: previous.version + 1 }));
    },
    decodeSnapshotItem: (raw: unknown) => decodeAlarm(raw as Raw),
    decodeDeltaItem: (raw: unknown) => decodeAlarm(raw as Raw),
  });
  return state;
}

/** One entry of an alarm's timeline (HIS `AlarmTimelineEntry`): transitions, comments, answers, escalations… */
export interface TimelineEntry {
  time: string;
  recordId: string;
  kind: string;
  actorUser: string | null;
  /** The display name now; null for an unknown or deleted user. */
  actorUserName?: string | null;
  actorSession?: string | null;
  clientKind?: number | null;
  /** The workstation of the actor's session: its enrolled name when verified, else what the client called it. */
  actorWorkstationName?: string | null;
  actorWorkstationVerified?: boolean;
  body: Record<string, unknown> | null;
}

/** What the reader may do to an alarm (`AlarmRights`, ALM §7.3): `transfer` is also taking it, `acknowledge` also answering its steps. */
export interface AlarmRights {
  acknowledge: boolean;
  comment: boolean;
  transfer: boolean;
  shelve: boolean;
  /** For how long at most, by the grant and the rule. */
  maxShelveSeconds: number;
  close: boolean;
  closeWithoutReport: boolean;
}

/**
 * `GET /alarms/{id}`: the alarm and its timeline; `procedure` (definition snapshot, ALM §8/§12) and its answers once
 * the server sends them (T2.11).
 */
export interface AlarmDetail {
  alarm: AlarmItem;
  rights?: AlarmRights;
  timeline: TimelineEntry[];
  procedure?: Procedure | null;
  procedureAnswers?: ProcedureAnswers | null;
}

export const alarmDetailPath = '/api/v1/alarms/{id}';

/**
 * An alarm's details. The server remembers a closed alarm for 24 hours; with `raisedAt`, an older one is read from the
 * history (HIS §7.1), without its procedure: `past`.
 */
export function useAlarmDetail(id: string | undefined, raisedAt?: string) {
  const { culture } = useCulture();
  const recent = keptQuery(useApiQuery<AlarmDetail>(alarmDetailPath, { path: { id } }, { enabled: id !== undefined }));
  const past = raisedAt !== undefined && recent.error?.code === 'alarms.not_found';
  const history = keptQuery(
    useApiQuery<{ alarm: HistoryAlarm; timeline: TimelineEntry[] }>(
      '/api/v1/history/alarms/{id}',
      { path: { id }, query: { raisedAt } },
      { enabled: past, retry: false },
    ),
  );
  const old = history.data;
  const data = useMemo<AlarmDetail | undefined>(
    () => (old === undefined ? undefined : { alarm: pastAlarm(old.alarm, culture), timeline: old.timeline }),
    [old, culture],
  );
  return past ? { ...history, data, past } : { ...recent, past };
}

/** Days of closed alarms on the device page. */
export const historyDays = 30;

const dayMs = 24 * 60 * 60 * 1000;

/** The oldest time shown, when the server refused a read that started before it (spec LIC §10). */
function oldestShown(error: unknown): string | undefined {
  return error instanceof ApiError &&
    error.code === 'licensing.restricted.history' &&
    typeof error.args['from'] === 'string'
    ? error.args['from']
    : undefined;
}

interface HistoryPage {
  items: HistoryAlarm[];
  nextCursor: string | null;
  /** The range the page was read with: a cursor is only valid with the same one. */
  range: { from: string; to: string };
  /** Set when the site shows only its latest history (licence restricted): the oldest time shown. */
  limitedFrom?: string | undefined;
}

/**
 * The closed alarms of a device, last raised first (`GET /history/alarms`, HIS §7.1). Every read from the start takes the
 * last {@link historyDays} days of that moment, so that a page that stays open follows the time.
 */
export function useDeviceAlarmHistory(deviceId: string) {
  const api = useApiClient();
  const list = useInfiniteQuery<HistoryPage, ApiError>({
    queryKey: ['/api/v1/history/alarms', 'device', deviceId],
    initialPageParam: undefined,
    queryFn: async ({ pageParam }) => {
      const next = pageParam as
        { cursor: string; range: HistoryPage['range']; limitedFrom?: string | undefined } | undefined;
      const now = Date.now();
      const range = next?.range ?? {
        from: new Date(now - historyDays * dayMs).toISOString(),
        // The clock of this computer may be behind the server's.
        to: new Date(now + dayMs).toISOString(),
      };
      const get = api.GET as unknown as (p: string, init: unknown) => Promise<{ data: unknown }>;
      const read = async (from: HistoryPage['range'], limitedFrom: string | undefined): Promise<HistoryPage> => {
        const query = {
          device: deviceId,
          state: 'closed',
          limit: 50,
          ...from,
          ...(next === undefined ? {} : { cursor: next.cursor }),
        };
        const page = (await get('/api/v1/history/alarms', { params: { query } })).data as Omit<
          HistoryPage,
          'range' | 'limitedFrom'
        >;
        return { ...page, range: from, limitedFrom };
      };
      try {
        return await read(range, next?.limitedFrom);
      } catch (error) {
        const oldest = next === undefined ? oldestShown(error) : undefined;
        if (oldest === undefined) {
          throw error;
        }
        // Start where the server still shows history, a minute later: its limit moves with the time.
        const from = new Date(Date.parse(oldest) + 60_000).toISOString();
        return await read({ ...range, from }, oldest);
      }
    },
    getNextPageParam: (last) =>
      last.nextCursor === null
        ? undefined
        : { cursor: last.nextCursor, range: last.range, limitedFrom: last.limitedFrom },
  });
  const kept = keptQuery<InfiniteData<HistoryPage>>(list);
  return {
    ...kept,
    // A list that was taken off the screen has no next page to offer.
    hasNextPage: kept.data !== undefined && list.hasNextPage,
    isFetchingNextPage: list.isFetchingNextPage,
    fetchNextPage: list.fetchNextPage,
    refetch: list.refetch,
  };
}

/** Re-reads the alarm's details (after an action, or when the live item changed). */
export function useInvalidateAlarm() {
  const client = useQueryClient();
  // Stable: an effect depends on it, and a new function per render would re-read the alarm after every render.
  return useCallback(
    (id: string) => client.invalidateQueries({ queryKey: [alarmDetailPath, { path: { id } }] }),
    [client],
  );
}

/** The operator actions of ALM §8 (`POST /alarms/{id}/<action>`), answered `204`. */
export type AlarmAction = 'acknowledge' | 'comment' | 'transfer' | 'take' | 'shelve' | 'unshelve' | 'close';

export function useAlarmAction(action: AlarmAction) {
  const invalidate = useInvalidateAlarm();
  return useApiMutation<unknown>('POST', `/api/v1/alarms/{id}/${action}`, {
    onSettled: (_data, _error, variables) => {
      const id = (variables.params as { path?: { id?: string } } | undefined)?.path?.id;
      if (id !== undefined) {
        void invalidate(id);
      }
    },
  });
}

export interface AcknowledgeResult {
  id: string;
  ok: boolean;
  error: { code: string; args?: Record<string, unknown> } | null;
}

/** `POST /alarms/acknowledge` with several ids: one result per alarm. */
export function useAcknowledgeMany() {
  return useApiMutation<{ results: AcknowledgeResult[] }>('POST', '/api/v1/alarms/acknowledge');
}

/** `POST /alarms/{id}/procedure/{stepId}`: one answer, saved at once (UIO §8). */
export function useAnswerStep() {
  const invalidate = useInvalidateAlarm();
  return useApiMutation<unknown>('POST', '/api/v1/alarms/{id}/procedure/{stepId}', {
    onSuccess: (_data, variables) => {
      const id = (variables.params as { path?: { id?: string } } | undefined)?.path?.id;
      if (id !== undefined) {
        void invalidate(id);
      }
    },
  });
}
