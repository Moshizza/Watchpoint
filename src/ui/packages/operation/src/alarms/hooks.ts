import { useQueryClient } from '@tanstack/react-query';
import { useApiMutation, useApiQuery } from '@watchpoint/api-client/react';
import { useLiveSubscription } from '@watchpoint/live';
import { useCallback, useEffect, useRef, useState } from 'react';
import type { Raw } from '../commands/model.ts';
import { keptQuery } from '../shared/keptQuery.ts';
import { decodeAlarm, type AlarmItem } from './model.ts';
import type { Procedure, ProcedureAnswers } from './procedure.ts';

export interface LiveAlarms {
  /** Open alarms by id. */
  items: ReadonlyMap<string, AlarmItem>;
  ready: boolean;
  /** Bumped on every applied batch (a cheap dependency for memoised sorting). */
  version: number;
}

const nextFrame = (callback: () => void): (() => void) => {
  if (typeof requestAnimationFrame === 'function') {
    const handle = requestAnimationFrame(callback);
    return () => cancelAnimationFrame(handle);
  }
  const handle = setTimeout(callback, 16);
  return () => clearTimeout(handle);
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

/**
 * `GET /alarms/{id}`: the alarm and its timeline; `procedure` (definition snapshot, ALM §8/§12) and its answers once
 * the server sends them (T2.11).
 */
export interface AlarmDetail {
  alarm: AlarmItem;
  timeline: TimelineEntry[];
  procedure?: Procedure | null;
  procedureAnswers?: ProcedureAnswers | null;
}

export const alarmDetailPath = '/api/v1/alarms/{id}';

export function useAlarmDetail(id: string | undefined) {
  return keptQuery(useApiQuery<AlarmDetail>(alarmDetailPath, { path: { id } }, { enabled: id !== undefined }));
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
