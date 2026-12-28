import type { AuthProvider } from '@watchpoint/api-client';
import { isTooMany } from './connection.ts';
import { createLiveClient, type LiveClient, type LiveClientOptions } from './client.ts';

/** How long to wait before the live stream is started again when its first connection failed (also: too many tabs, API §8.7). */
export const restartMs = 5000;

/**
 * Runs the live stream while there is a session. A refresh of the same session leaves it alone (the live client renews its own
 * token). `onFailed`: there is no live data, and the page must say so. `ended` is to be called when the node ended the stream for
 * good: the next session, or refresh, starts it again.
 */
export function keepLive(
  auth: Pick<AuthProvider, 'subscribe'>,
  live: Pick<LiveClient, 'start' | 'stop'>,
  onFailed: (error: unknown) => void,
): { ended(): void; running(): boolean } {
  let running: string | undefined;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const start = async (session: string) => {
    try {
      await live.start();
    } catch (error) {
      if (running !== session) {
        return;
      }
      onFailed(error);
      timer = setTimeout(() => {
        if (running === session) {
          void start(session);
        }
      }, restartMs);
    }
  };
  auth.subscribe((session) => {
    const next = session?.sessionId;
    if (next === running) {
      return;
    }
    const before = running;
    running = next;
    clearTimeout(timer);
    void (async () => {
      if (before !== undefined) {
        await live.stop();
      }
      if (next !== undefined && running === next) {
        await start(next);
      }
    })();
  });
  return {
    ended: () => {
      running = undefined;
      clearTimeout(timer);
    },
    running: () => running !== undefined,
  };
}

export interface SessionLiveOptions extends LiveClientOptions {
  /** The session has the most live connections it may have, in other tabs or windows. Told after `onStatus('disconnected')`. */
  onTooMany?: () => void;
}

export interface SessionLive {
  live: LiveClient;
  /** Ends the stream until the next session, or refresh: the node will not take it now. */
  end(): void;
  running(): boolean;
}

/**
 * The live client of an app, run by its session: started with it, started again when the first connection failed, stopped with it.
 * Between the attempts to get a first connection the status stays `disconnected`, so that the page goes on saying that there is
 * no live data.
 */
export function createSessionLive(options: SessionLiveOptions): SessionLive {
  let failed = false;
  const live = createLiveClient({
    ...options,
    onStatus: (status) => {
      if (status !== 'connecting' || !failed) {
        failed = false;
        options.onStatus?.(status);
      }
    },
    onClosing: (reason) => {
      stream.ended();
      options.onClosing?.(reason);
    },
  });
  const stream = keepLive(options.auth, live, (error) => {
    failed = true;
    options.onStatus?.('disconnected');
    if (isTooMany(error)) {
      options.onTooMany?.();
    }
  });
  return {
    live,
    end: () => {
      stream.ended();
      void live.stop();
    },
    running: stream.running,
  };
}
