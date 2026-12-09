/** Automatic retry interval of the offline page (spec DSK §4.2 step 4). */
export const offlineRetryMs = 10_000;

export interface Timers {
  setTimeout(callback: () => void, ms: number): unknown;
  clearTimeout(handle: unknown): void;
  now(): number;
}

export interface OfflineState {
  attempts: number;
  /** Epoch ms of the next automatic attempt (shown as a countdown), undefined while attempting or stopped. */
  nextAttemptAt: number | undefined;
  attempting: boolean;
}

/**
 * Retries the profile's nodes every 10 s while the offline page is shown (spec DSK §4.2 step 4,
 * DSK-U-017); "retry now" runs at once and restarts the countdown; stops on success or when the user
 * switches profile.
 */
export class OfflineRetry {
  private handle: unknown;
  private stopped = true;
  private current: OfflineState = { attempts: 0, nextAttemptAt: undefined, attempting: false };
  private readonly options: {
    attempt: () => Promise<boolean>;
    timers: Timers;
    intervalMs?: number;
    onChange?: (state: OfflineState) => void;
  };

  constructor(options: {
    attempt: () => Promise<boolean>;
    timers: Timers;
    intervalMs?: number;
    onChange?: (state: OfflineState) => void;
  }) {
    this.options = options;
  }

  get state(): OfflineState {
    return this.current;
  }

  start(): void {
    this.stopped = false;
    this.current = { attempts: 0, nextAttemptAt: undefined, attempting: false };
    this.schedule();
  }

  stop(): void {
    this.stopped = true;
    this.options.timers.clearTimeout(this.handle);
    this.handle = undefined;
    this.publish({ ...this.current, nextAttemptAt: undefined });
  }

  /** Attempts now (button on the offline page); a no-op while an attempt is running. */
  async retryNow(): Promise<boolean> {
    if (this.stopped || this.current.attempting) {
      return false;
    }
    this.options.timers.clearTimeout(this.handle);
    this.publish({ attempts: this.current.attempts + 1, nextAttemptAt: undefined, attempting: true });
    let ok = false;
    try {
      ok = await this.options.attempt();
    } catch {
      ok = false;
    }
    this.publish({ ...this.current, attempting: false });
    if (ok) {
      this.stop();
    } else if (!this.stopped) {
      this.schedule();
    }
    return ok;
  }

  private schedule(): void {
    const interval = this.options.intervalMs ?? offlineRetryMs;
    this.handle = this.options.timers.setTimeout(() => {
      void this.retryNow();
    }, interval);
    this.publish({ ...this.current, nextAttemptAt: this.options.timers.now() + interval });
  }

  private publish(state: OfflineState): void {
    this.current = state;
    this.options.onChange?.(state);
  }
}
