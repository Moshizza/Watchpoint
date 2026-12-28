import type { LiveStatus } from '@watchpoint/live';

export interface LiveStatusSnapshot {
  status: LiveStatus;
  /** When the live stream last delivered something (epoch ms), for "Last update 10:41:05". */
  lastUpdateAt: number | undefined;
  /** Not connected because other tabs or windows have all the live connections of the session (API §8.7). */
  tooMany?: boolean;
  /** The node dropped updates that this connection was too slow for, and sent the lists again, less than a minute ago (API §8.6). */
  slow?: boolean;
}

export const slowShownMs = 60_000;

/** Observable live status: the app passes `set` as the live client's `onStatus` and `touch` when data arrives. */
export interface LiveStatusFeed {
  get(): LiveStatusSnapshot;
  set(status: LiveStatus): void;
  /** The reason of the `disconnected` there is; the next status ends it. */
  tooMany(): void;
  /** Updates were dropped; said for {@link slowShownMs} after the last time. */
  slow(): void;
  touch(at?: number): void;
  subscribe(listener: () => void): () => void;
}

export function createLiveStatusFeed(
  initial: LiveStatus = 'connected',
  now: () => number = () => Date.now(),
): LiveStatusFeed {
  let snapshot: LiveStatusSnapshot = { status: initial, lastUpdateAt: initial === 'connected' ? now() : undefined };
  let slowTimer: ReturnType<typeof setTimeout> | undefined;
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
        publish({
          status,
          lastUpdateAt: snapshot.status === 'connected' ? now() : snapshot.lastUpdateAt,
          slow: snapshot.slow === true,
        });
      }
    },
    tooMany() {
      if (snapshot.tooMany !== true) {
        publish({ ...snapshot, tooMany: true });
      }
    },
    slow() {
      clearTimeout(slowTimer);
      slowTimer = setTimeout(() => {
        publish({ ...snapshot, slow: false });
      }, slowShownMs);
      if (snapshot.slow !== true) {
        publish({ ...snapshot, slow: true });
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
