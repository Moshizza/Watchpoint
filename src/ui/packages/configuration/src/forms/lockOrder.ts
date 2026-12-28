import { ApiError } from '@watchpoint/api-client';
import type { ConfigApi, ObjectRef, SoftLock } from '../shared/configApi.ts';

/** How long after a release that failed it is tried again, the last time about two minutes later (UIF §5.8). */
export const releaseAgainMs = [2_000, 5_000, 10_000, 20_000, 30_000, 60_000] as const;

/** The requests about the lock of one object, one after the other. */
interface Lane {
  last: Promise<unknown>;
  /** Gives up a release that waits for its next try. */
  forget: (() => void) | undefined;
}

const lanes = new WeakMap<ConfigApi, Map<string, Lane>>();

function laneOf(api: ConfigApi, ref: ObjectRef): Lane {
  const all = lanes.get(api) ?? new Map<string, Lane>();
  lanes.set(api, all);
  const key = `${ref.type}/${ref.id}`;
  const lane = all.get(key) ?? { last: Promise.resolve(), forget: undefined };
  all.set(key, lane);
  return lane;
}

/** Whether asking again can help: the server was not reached or could not answer. */
const mayPass = (error: unknown) =>
  !(error instanceof ApiError) || error.status >= 500 || error.status === 429 || error.status === 401;

/** Frees a lock when the page is closed, as far as the browser still sends it; returns how to take that back. */
export function freeOnClose(api: ConfigApi, lockId: string): () => void {
  const free = () => {
    void api.releaseLock(lockId, true).catch(() => undefined);
  };
  window.addEventListener('pagehide', free);
  return () => {
    window.removeEventListener('pagehide', free);
  };
}

/**
 * Takes, renews and frees the soft lock of an object in one order for the whole window, so that what one editor of it still
 * asks never crosses what the next one asks. The holder who takes a lock again gets a new id, and the old one is gone (CFG §9).
 */
export function lockOrder(api: ConfigApi, ref: ObjectRef) {
  const lane = laneOf(api, ref);
  const inOrder = <T>(ask: () => Promise<T>): Promise<T> => {
    const answer = lane.last.then(ask);
    lane.last = answer.catch(() => undefined);
    return answer;
  };
  const release = (lockId: string, tries = 0): void => {
    void inOrder(() => api.releaseLock(lockId)).catch((error: unknown) => {
      const delay = releaseAgainMs[tries];
      if (delay === undefined || !mayPass(error)) {
        return;
      }
      const stay = freeOnClose(api, lockId);
      const timer = setTimeout(() => {
        lane.forget?.();
        release(lockId, tries + 1);
      }, delay);
      lane.forget = () => {
        clearTimeout(timer);
        stay();
        lane.forget = undefined;
      };
    });
  };
  return {
    acquire: (): Promise<SoftLock> =>
      inOrder(() => {
        // It is wanted again: the release that failed before must not free it.
        lane.forget?.();
        return api.acquireLock(ref);
      }),
    renew: (lockId: string): Promise<SoftLock> => inOrder(() => api.renewLock(lockId)),
    /** Frees the lock, and tries again for a while when that fails. */
    release: (lockId: string) => {
      release(lockId);
    },
  };
}
