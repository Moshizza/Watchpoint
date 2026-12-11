/** Electron's `render-process-gone` details, the field used here. */
export interface GoneDetails {
  reason: string;
}

export interface CrashRecoveryOptions {
  reload(): void;
  /** Tells the user the page was reloaded (non-blocking). */
  notice(): void;
  /** Too many crashes in a row: stop reloading and show the shell's error page instead. */
  giveUp(): void;
  now?: () => number;
  log?: (message: string) => void;
}

/** Crashes within this window count as a crash loop. */
const loopWindowMs = 60_000;
const maxReloads = 3;

/**
 * A window's renderer died (spec DSK §12–§13, DSK-U-034): reload it and tell the user, except after a
 * clean exit; a renderer that keeps crashing (more than 3 times in a minute) is not reloaded again, the
 * shell's error page is shown instead so a kiosk screen does not spin forever.
 */
export class CrashRecovery {
  private readonly options: CrashRecoveryOptions;
  private readonly now: () => number;
  private crashes: number[] = [];

  constructor(options: CrashRecoveryOptions) {
    this.options = options;
    this.now = options.now ?? Date.now;
  }

  onGone(details: GoneDetails): void {
    this.options.log?.(`renderer gone: ${details.reason}`);
    if (details.reason === 'clean-exit') {
      return;
    }
    const now = this.now();
    this.crashes = [...this.crashes.filter((at) => now - at < loopWindowMs), now];
    if (this.crashes.length > maxReloads) {
      this.crashes = [];
      this.options.log?.('renderer keeps crashing; reload stopped');
      this.options.giveUp();
      return;
    }
    this.options.reload();
    this.options.notice();
  }
}
