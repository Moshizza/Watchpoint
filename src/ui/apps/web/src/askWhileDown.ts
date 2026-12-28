import type { LiveStatusFeed } from '@watchpoint/operation';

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
