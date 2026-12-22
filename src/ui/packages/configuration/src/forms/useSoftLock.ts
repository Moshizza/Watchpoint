import { ApiError } from '@watchpoint/api-client';
import { useCallback, useEffect, useState } from 'react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import type { ObjectRef, SoftLock } from '../shared/configApi.ts';

/** How often a held soft lock is renewed (UIF §5.8). */
export const lockRenewMs = 60_000;

export type SoftLockState =
  { kind: 'none' } | { kind: 'pending' } | { kind: 'mine'; lock: SoftLock } | { kind: 'other'; lock: SoftLock };

/**
 * The soft lock of an object's editor (UIF §5.8, CFG §9): acquired on opening and renewed every 60 s, released on
 * closing; when someone else holds it the editor is read-only and `config.locks.break` holders can take over.
 */
export function useSoftLock(ref: ObjectRef, enabled: boolean) {
  const { api } = useDrafts();
  const [state, setState] = useState<SoftLockState>(enabled ? { kind: 'pending' } : { kind: 'none' });
  const [attempt, setAttempt] = useState(0);
  const { type, id } = ref;

  useEffect(() => {
    if (!enabled) {
      return undefined;
    }
    let alive = true;
    let lockId: string | undefined;
    let timer: ReturnType<typeof setInterval> | undefined;
    void (async () => {
      try {
        const lock = await api.acquireLock({ type, id });
        if (!alive) {
          await api.releaseLock(lock.id).catch(() => undefined);
          return;
        }
        lockId = lock.id;
        setState({ kind: 'mine', lock });
        timer = setInterval(() => {
          void api
            .renewLock(lock.id)
            .then((renewed) => {
              if (alive) {
                setState({ kind: 'mine', lock: renewed });
              }
            })
            .catch(() => undefined);
        }, lockRenewMs);
      } catch (error) {
        if (!alive) {
          return;
        }
        if (error instanceof ApiError && error.code === 'config.lock.held_by') {
          const held = await api.findLock({ type, id }).catch(() => undefined);
          if (alive) {
            setState(held === undefined ? { kind: 'none' } : { kind: 'other', lock: held });
          }
        } else {
          // Types without locks, or a failure: the server re-checks every change anyway.
          setState({ kind: 'none' });
        }
      }
    })();
    return () => {
      alive = false;
      if (timer !== undefined) {
        clearInterval(timer);
      }
      if (lockId !== undefined) {
        void api.releaseLock(lockId).catch(() => undefined);
      }
    };
  }, [api, type, id, enabled, attempt]);

  const takeOver = useCallback(
    async (reason: string) => {
      await api.breakLock({ type, id }, reason);
      setState({ kind: 'pending' });
      setAttempt((previous) => previous + 1);
    },
    [api, type, id],
  );
  return { state: enabled ? state : ({ kind: 'none' } as SoftLockState), takeOver };
}
