import { ApiError } from '@watchpoint/api-client';
import { useOperation } from '@watchpoint/operation';
import { useCallback, useEffect, useRef, useState } from 'react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import type { ObjectRef, SoftLock } from '../shared/configApi.ts';
import { freeOnClose, lockOrder } from './lockOrder.ts';

/** How often a held soft lock is renewed (UIF §5.8). */
export const lockRenewMs = 60_000;

/** How often it is looked whether an object somebody else holds is free, and how soon a request without an answer is made again. */
export const lockWaitMs = 5_000;

/** `none`: the object has no lock. Only with `none` or `mine` may it be changed. */
export type SoftLockState =
  | { kind: 'none' }
  | { kind: 'pending' }
  | { kind: 'mine'; lock: SoftLock }
  | { kind: 'other'; lock: SoftLock }
  /** Another window of the same person took it last; it is taken back only when that person says so. */
  | { kind: 'elsewhere' }
  /** The lock could not be taken; it is asked for again. */
  | { kind: 'failed'; error: unknown };

/**
 * The soft lock of an object's editor (UIF §5.8, CFG §9): acquired on opening and renewed every 60 s, released on
 * closing; when someone else holds it the editor is read-only and `config.locks.break` holders can take over. When they
 * let go, the lock is acquired and the object read again (`onFree`) before it can be edited. A lock lost meanwhile (taken
 * over, expired) is asked for again, so the editor becomes read-only when somebody else has it. Without an answer that
 * confirms the lock the editor is read-only too, and asks again. The window that took the lock last has it: another one of the
 * same person finds out at its next renewal and is read-only until that person goes on there (`goOn`).
 */
export function useSoftLock(ref: ObjectRef, enabled: boolean, onFree: () => Promise<void>) {
  const { api } = useDrafts();
  const { auth } = useOperation();
  const me = auth.session?.user?.id;
  const [attempt, setAttempt] = useState(0);
  const waited = useRef(false);
  const readAgain = useRef(onFree);
  useEffect(() => {
    readAgain.current = onFree;
  });
  const { type, id } = ref;
  // An editor may stay when its address changes to another object: what is known of one lock says nothing about the next.
  const object = `${type}/${id}`;
  const [known, setKnown] = useState<{ object: string; state: SoftLockState }>({ object, state: { kind: 'pending' } });
  const state: SoftLockState = known.object === object ? known.state : { kind: 'pending' };
  const setState = useCallback(
    (next: SoftLockState) => {
      setKnown({ object, state: next });
    },
    [object],
  );

  useEffect(() => {
    if (!enabled) {
      return undefined;
    }
    const order = lockOrder(api, { type, id });
    let alive = true;
    let lockId: string | undefined;
    let stay: (() => void) | undefined;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const after = (ms: number, action: () => void) => {
      timer = setTimeout(action, ms);
    };
    const retry = () => {
      setAttempt((previous) => previous + 1);
    };
    /** The lock is not there any more. Two windows of one person must not take it from each other in turns. */
    const lost = async () => {
      // Somebody may have changed the object since.
      waited.current = true;
      try {
        const now = await api.findLock({ type, id });
        if (alive && now !== undefined && now.user === me) {
          setState({ kind: 'elsewhere' });
        } else if (alive) {
          retry();
        }
      } catch (error) {
        if (alive) {
          setState({ kind: 'failed', error });
          after(lockWaitMs, () => void lost());
        }
      }
    };
    const renewIn = (ms: number, held: string) => {
      after(ms, () => {
        order
          .renew(held)
          .then((renewed) => {
            if (alive) {
              setState({ kind: 'mine', lock: renewed });
              renewIn(lockRenewMs, held);
            }
          })
          .catch((error: unknown) => {
            if (!alive) {
              return;
            }
            if (error instanceof ApiError && error.code === 'config.lock.not_found') {
              lockId = undefined;
              setState({ kind: 'pending' });
              void lost();
            } else {
              renewIn(lockWaitMs, held);
            }
          });
      });
    };
    const lookIn = (ms: number, held: string) => {
      after(ms, () => {
        api
          .findLock({ type, id })
          .then((now) => {
            if (alive && now?.id !== held) {
              retry();
            } else if (alive) {
              lookIn(ms, held);
            }
          })
          .catch(() => {
            if (alive) {
              lookIn(ms, held);
            }
          });
      });
    };
    void (async () => {
      try {
        const lock = await order.acquire();
        if (!alive) {
          order.release(lock.id);
          return;
        }
        lockId = lock.id;
        stay = freeOnClose(api, lock.id);
        if (waited.current) {
          // Whoever held it may have changed the object.
          waited.current = false;
          await readAgain.current().catch(() => undefined);
          if (!alive) {
            return;
          }
        }
        setState({ kind: 'mine', lock });
        renewIn(lockRenewMs, lock.id);
      } catch (error) {
        if (!alive) {
          return;
        }
        const code = error instanceof ApiError ? error.code : undefined;
        if (code === 'config.lock.not_supported') {
          setState({ kind: 'none' });
          return;
        }
        waited.current = true;
        const held =
          code === 'config.lock.held_by' ? await api.findLock({ type, id }).catch(() => undefined) : undefined;
        if (!alive) {
          return;
        }
        if (held !== undefined) {
          setState({ kind: 'other', lock: held });
          lookIn(lockWaitMs, held.id);
          return;
        }
        setState(code === 'config.lock.held_by' ? { kind: 'pending' } : { kind: 'failed', error });
        // Who may not change the object is not asked every few seconds.
        after(error instanceof ApiError && error.status === 403 ? lockRenewMs : lockWaitMs, retry);
      }
    })();
    return () => {
      alive = false;
      clearTimeout(timer);
      stay?.();
      if (lockId !== undefined) {
        order.release(lockId);
      }
    };
  }, [api, type, id, enabled, attempt, me, setState]);

  const takeOver = useCallback(
    async (reason: string) => {
      await api.breakLock({ type, id }, reason);
      setState({ kind: 'pending' });
      setAttempt((previous) => previous + 1);
    },
    [api, type, id, setState],
  );
  /** Takes the lock back from another window of the same person. */
  const goOn = useCallback(() => {
    setState({ kind: 'pending' });
    setAttempt((previous) => previous + 1);
  }, [setState]);
  return { state: enabled ? state : ({ kind: 'none' } as SoftLockState), takeOver, goOn };
}
