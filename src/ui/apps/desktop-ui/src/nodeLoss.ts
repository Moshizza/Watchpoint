import type { LiveStatusFeed } from '@watchpoint/operation';

/** How long the live stream may stay down before the UI checks REST and asks for failover (spec DSK §4.2 step 5). */
export const nodeLossGraceMs = 30_000;

export interface NodeLossTimers {
  setTimeout(callback: () => void, ms: number): unknown;
  clearTimeout(handle: unknown): void;
}

/**
 * Watches for the loss of the node (spec DSK §4.2 step 5): when the live status has not been `connected`
 * for 30 s and REST fails too, asks the shell to fail over to the next node URL (the shell reloads the UI
 * there and the session survives through the stored refresh token). Returns a function that stops watching.
 */
export function watchNodeLoss(options: {
  feed: Pick<LiveStatusFeed, 'get' | 'subscribe'>;
  restAlive: () => Promise<boolean>;
  failover: () => Promise<void>;
  timers?: NodeLossTimers;
  graceMs?: number;
}): () => void {
  const timers: NodeLossTimers = options.timers ?? {
    setTimeout: (callback, ms) => globalThis.setTimeout(callback, ms),
    clearTimeout: (handle) => globalThis.clearTimeout(handle as ReturnType<typeof setTimeout>),
  };
  const grace = options.graceMs ?? nodeLossGraceMs;
  let timer: unknown;
  let stopped = false;
  let requested = false;

  const arm = () => {
    timer ??= timers.setTimeout(() => void check(), grace);
  };
  const disarm = () => {
    if (timer !== undefined) {
      timers.clearTimeout(timer);
      timer = undefined;
    }
  };
  const check = async () => {
    timer = undefined;
    if (stopped || options.feed.get().status === 'connected') {
      return;
    }
    let alive = false;
    try {
      alive = await options.restAlive();
    } catch {
      alive = false;
    }
    if (stopped || options.feed.get().status === 'connected') {
      return;
    }
    if (alive || requested) {
      arm();
      return;
    }
    requested = true;
    await options.failover();
  };
  const update = () => {
    if (options.feed.get().status === 'connected') {
      requested = false;
      disarm();
    } else {
      arm();
    }
  };

  update();
  const unsubscribe = options.feed.subscribe(update);
  return () => {
    stopped = true;
    disarm();
    unsubscribe();
  };
}
