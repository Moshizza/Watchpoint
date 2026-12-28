import type { LiveStatus } from '@watchpoint/live';

export interface LiveStatusSnapshot {
  status: LiveStatus;
  /** When the live stream last delivered something (epoch ms), for "Last update 10:41:05". */
  lastUpdateAt: number | undefined;
  /** Not connected because other tabs or windows have all the live connections of the session (API §8.7). */
  tooMany?: boolean;
}

/** Observable live status: the app passes `set` as the live client's `onStatus` and `touch` when data arrives. */
export interface LiveStatusFeed {
  get(): LiveStatusSnapshot;
  set(status: LiveStatus): void;
  /** The reason of the `disconnected` there is; the next status ends it. */
  tooMany(): void;
  touch(at?: number): void;
  subscribe(listener: () => void): () => void;
}

export function createLiveStatusFeed(
  initial: LiveStatus = 'connected',
  now: () => number = () => Date.now(),
): LiveStatusFeed {
  let snapshot: LiveStatusSnapshot = { status: initial, lastUpdateAt: initial === 'connected' ? now() : undefined };
  const listeners = new Set<() => void>();
  const publish = (next: LiveStatusSnapshot) => {
    snapshot = next;
    for (const listener of [...listeners]) {
      listener();
    }
  };
  return {
    get: () => snapshot,
    set(status) {
      if (status !== snapshot.status) {
        // The last update is the instant the stream was last healthy.
        publish({ status, lastUpdateAt: snapshot.status === 'connected' ? now() : snapshot.lastUpdateAt });
      }
    },
    tooMany() {
      if (snapshot.tooMany !== true) {
        publish({ ...snapshot, tooMany: true });
      }
    },
    touch(at = now()) {
      publish({ ...snapshot, lastUpdateAt: at });
    },
    subscribe(listener) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
  };
}
