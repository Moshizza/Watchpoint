/** The part of Electron's `app` used for the single-instance lock. */
export interface InstanceApp {
  requestSingleInstanceLock(): boolean;
  quit(): void;
  on(event: 'second-instance', listener: () => void): unknown;
}

export interface FocusableWindow {
  isMinimized(): boolean;
  restore(): void;
  show(): void;
  focus(): void;
}

/**
 * Single-instance lock (spec DSK §4.2 step 1, DSK-U-016): a second launch quits and the first instance
 * brings its window to the front; `--new-instance` (kiosk multi-screen setups) skips the lock.
 * Returns whether this process should go on starting.
 */
export function acquireSingleInstance(
  app: InstanceApp,
  argv: readonly string[],
  mainWindow: () => FocusableWindow | undefined,
): boolean {
  if (argv.includes('--new-instance')) {
    return true;
  }
  if (!app.requestSingleInstanceLock()) {
    app.quit();
    return false;
  }
  app.on('second-instance', () => {
    const window = mainWindow();
    if (window !== undefined) {
      focusWindow(window);
    }
  });
  return true;
}

export function focusWindow(window: FocusableWindow): void {
  if (window.isMinimized()) {
    window.restore();
  }
  window.show();
  window.focus();
}
