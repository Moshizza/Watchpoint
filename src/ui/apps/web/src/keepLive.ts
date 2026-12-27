import type { AuthProvider } from '@watchpoint/api-client';
import type { LiveClient } from '@watchpoint/live';
import type { LiveStatusFeed } from '@watchpoint/operation';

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
  onFailed: () => void,
): { ended(): void; running(): boolean } {
  let running: string | undefined;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const start = async (session: string) => {
    try {
      await live.start();
    } catch {
      if (running !== session) {
        return;
      }
      onFailed();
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

/** How often the node is asked while the live stream is down. */
export const askMs = 10_000;

/**
 * Asks the node something small while the live stream is down. A refused connection does not say why; the answer to a request
 * does, for instance that this network is not allowed (spec WEB §7).
 */
export function askWhileDown(feed: Pick<LiveStatusFeed, 'get' | 'subscribe'>, ask: () => Promise<unknown>): void {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const update = () => {
    if (['connected', 'connecting'].includes(feed.get().status)) {
      clearTimeout(timer);
      timer = undefined;
      return;
    }
    timer ??= setTimeout(() => {
      timer = undefined;
      void ask()
        .catch(() => undefined)
        .finally(update);
    }, askMs);
  };
  feed.subscribe(update);
  update();
}
