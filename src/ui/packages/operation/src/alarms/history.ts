import { useEffect, useState } from 'react';
import type { TimelineEntry } from './hooks.ts';
import type { AlarmItem } from './model.ts';

/** An entry the signed-in user's own action writes: more than `before` of their entries of this kind are expected. */
export interface AwaitedEntry {
  alarmId: string;
  kind: 'alarm.commented' | 'alarm.procedureAnswered';
  before: number;
}

/** How many entries of this kind somebody wrote: a colleague may do the same at the same time. */
export const entriesOf = (timeline: readonly TimelineEntry[], kind: string, user: string | undefined): number =>
  timeline.filter((entry) => entry.kind === kind && entry.actorUser === user).length;

const detailOf = (entry: TimelineEntry | undefined) =>
  (entry?.body?.['detail'] ?? undefined) as Record<string, unknown> | undefined;

/**
 * Whether the history already holds what the alarm shows (ALM §11: it is written after the live state, record by
 * record). Every transition entry carries the state, priority and count after it (HIS §5); the level is in the
 * detail of `alarm.escalated` and the owner in the detail of `alarm.transferred`.
 */
export function historyHolds(alarm: AlarmItem, timeline: readonly TimelineEntry[]): boolean {
  // Notification status entries carry no state.
  const transitions = timeline
    .filter((entry) => typeof entry.body?.['state'] === 'string')
    .sort((a, b) => (a.time < b.time ? -1 : a.time > b.time ? 1 : 0));
  const last = transitions.at(-1)?.body;
  if (last === undefined || last === null) {
    return false;
  }
  if (last['state'] !== alarm.state || last['priority'] !== alarm.priority || Number(last['count']) < alarm.count) {
    return false;
  }
  if (
    alarm.escalationLevel > 0 &&
    !transitions.some((e) => e.kind === 'alarm.escalated' && Number(detailOf(e)?.['level']) >= alarm.escalationLevel)
  ) {
    return false;
  }
  const owner = alarm.ownerUser ?? alarm.ownerGroup;
  return owner === null || detailOf(transitions.findLast((e) => e.kind === 'alarm.transferred'))?.['to'] === owner;
}

/** How often open details are read again: a message about the alarm changes nothing that the live list shows (NOT §7). */
export const messagesInterval = 15_000;

/** Reads an alarm whose history is complete again now and then, for the messages about it. */
export function useFollowMessages(active: boolean, reread: () => Promise<unknown>) {
  useEffect(() => {
    if (!active) {
      return undefined;
    }
    const timer = setInterval(() => void reread(), messagesInterval);
    return () => clearInterval(timer);
  }, [active, reread]);
}

/** Waits before each further read while the history is behind: about 8 s in all. */
const delays = [250, 500, 1000, 2000, 4000];

/**
 * Reads the alarm again while its history is `behind`, with a growing pause and at most `delays.length` times per
 * `change`; nothing runs otherwise or once unmounted. `gaveUp` once the last read left it behind; `retry` starts over.
 */
export function useFollowHistory(behind: boolean, change: string, reread: () => Promise<unknown>) {
  const [givenUp, setGivenUp] = useState<string>();
  const [round, setRound] = useState(0);
  const key = `${change}#${round}`;
  useEffect(() => {
    if (!behind) {
      return;
    }
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout>;
    let attempt = 0;
    const next = () => {
      const delay = delays[attempt++];
      if (delay === undefined) {
        setGivenUp(key);
        return;
      }
      timer = setTimeout(() => {
        void reread().then(() => {
          if (!cancelled) {
            next();
          }
        });
      }, delay);
    };
    next();
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [behind, key, reread]);
  return {
    gaveUp: behind && givenUp === key,
    retry: () => {
      setRound((previous) => previous + 1);
      void reread();
    },
  };
}
