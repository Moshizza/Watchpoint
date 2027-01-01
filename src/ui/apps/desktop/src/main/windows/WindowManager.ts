import skins from '@watchpoint/ui/skins.json' with { type: 'json' };
import { BrowserWindow, dialog, type BrowserWindowConstructorOptions, type Input } from 'electron';
import type { LocalPage, ShellWindow } from '../Shell.ts';
import { guardWebContents, localOrigin, secureWebPreferences, type ExternalLinks } from '../security/Hardening.ts';
import type { MainTexts } from '../texts.ts';
import { CrashRecovery } from './CrashRecovery.ts';

/** What a window shows until its page is there: the ground of the standard skin, dark (UIC §9.1). */
const backgroundColor = skins.skins[skins.standard as keyof typeof skins.skins].dark.colours.bg;

/** Kiosk mode's window rules (spec DSK §12, `KioskGuard`). */
export interface KioskWindowRules {
  windowOptions(): BrowserWindowConstructorOptions;
  onInput(input: Input): boolean;
  canClose(): boolean;
}

export interface WindowManagerOptions {
  preload: string;
  devTools: boolean;
  texts: MainTexts;
  activeOrigin: () => string | undefined;
  links: ExternalLinks;
  /** A main-frame load of the node UI failed (node down, certificate refused). */
  onLoadFailed: () => void;
  /** The main window's renderer keeps crashing: show the shell's error page (spec DSK §13). */
  onRendererGaveUp: () => void;
  /** Present in kiosk mode: full-screen windows that refuse to close (spec DSK §12). */
  kiosk?: KioskWindowRules | undefined;
  log: (message: string) => void;
}

/** ERR_ABORTED: a load replaced by another one, not a failure. */
const aborted = -3;

/** The shell's Electron windows: the main window (spec DSK §3) and the secondary windows of part 2 (§9). */
export class WindowManager implements ShellWindow {
  private readonly options: WindowManagerOptions;
  private window: BrowserWindow | undefined;
  private insecure = false;
  private pageTitle = 'Watchpoint';

  constructor(options: WindowManagerOptions) {
    this.options = options;
  }

  get main(): BrowserWindow | undefined {
    return this.window;
  }

  create(): BrowserWindow {
    const window = new BrowserWindow({
      width: 1440,
      height: 900,
      minWidth: 960,
      minHeight: 600,
      show: false,
      title: 'Watchpoint',
      backgroundColor,
      ...this.options.kiosk?.windowOptions(),
      webPreferences: secureWebPreferences({ preload: this.options.preload, devTools: this.options.devTools }),
    });
    const contents = window.webContents;
    guardWebContents(contents, {
      activeOrigin: this.options.activeOrigin,
      links: this.options.links,
      log: this.options.log,
    });
    window.once('ready-to-show', () => window.show());
    window.on('page-title-updated', (event, title) => {
      event.preventDefault();
      this.pageTitle = title || 'Watchpoint';
      this.applyTitle();
    });
    contents.on('did-fail-load', (_event, errorCode, _description, url, isMainFrame) => {
      if (isMainFrame && errorCode !== aborted && !url.startsWith(`${localOrigin}/`)) {
        this.options.log(`load failed (${String(errorCode)})`);
        this.options.onLoadFailed();
      }
    });
    const crashes = new CrashRecovery({
      reload: () => {
        if (!window.isDestroyed()) {
          contents.reload();
        }
      },
      notice: () => {
        if (!window.isDestroyed()) {
          void dialog.showMessageBox(window, { type: 'warning', message: this.options.texts.crashed });
        }
      },
      giveUp: this.options.onRendererGaveUp,
      log: this.options.log,
    });
    contents.on('render-process-gone', (_event, details) => {
      crashes.onGone(details);
    });
    this.applyKiosk(window);
    window.on('closed', () => {
      this.window = undefined;
    });
    this.window = window;
    return window;
  }

  /**
   * A secondary window (undocked panel, workspace) on the main window's node: same hardening and
   * navigation guard as the main window; a failed load is logged only (no failover from here).
   */
  createSecondary(bounds: { x: number; y: number; width: number; height: number }): BrowserWindow {
    const window = new BrowserWindow({
      ...bounds,
      minWidth: 480,
      minHeight: 320,
      show: false,
      title: 'Watchpoint',
      backgroundColor,
      ...this.options.kiosk?.windowOptions(),
      webPreferences: secureWebPreferences({ preload: this.options.preload, devTools: this.options.devTools }),
    });
    const contents = window.webContents;
    guardWebContents(contents, {
      activeOrigin: this.options.activeOrigin,
      links: this.options.links,
      log: this.options.log,
    });
    window.once('ready-to-show', () => window.show());
    contents.on('did-fail-load', (_event, errorCode, _description, _url, isMainFrame) => {
      if (isMainFrame && errorCode !== aborted) {
        this.options.log(`secondary window load failed (${String(errorCode)})`);
      }
    });
    // A secondary window has no error page of its own: it reloads, and stops after a crash loop.
    const crashes = new CrashRecovery({
      reload: () => {
        if (!window.isDestroyed()) {
          contents.reload();
        }
      },
      notice: () => undefined,
      giveUp: () => undefined,
      log: (message) => {
        this.options.log(`secondary ${message}`);
      },
    });
    contents.on('render-process-gone', (_event, details) => {
      crashes.onGone(details);
    });
    this.applyKiosk(window);
    return window;
  }

  /**
   * A small modal window over the main window showing a shell page (kiosk exit prompt, spec DSK §12):
   * same hardening, not resizable, not in the taskbar; closed by the caller.
   */
  createDialog(page: 'kiosk-exit'): BrowserWindow {
    const parent = this.window;
    const window = new BrowserWindow({
      width: 440,
      height: 420,
      resizable: false,
      minimizable: false,
      maximizable: false,
      fullscreenable: false,
      skipTaskbar: true,
      alwaysOnTop: this.options.kiosk !== undefined,
      show: false,
      title: 'Watchpoint',
      backgroundColor,
      ...(parent === undefined ? {} : { parent, modal: true }),
      webPreferences: secureWebPreferences({ preload: this.options.preload, devTools: this.options.devTools }),
    });
    window.setMenuBarVisibility(false);
    guardWebContents(window.webContents, {
      activeOrigin: () => undefined,
      links: this.options.links,
      log: this.options.log,
    });
    window.once('ready-to-show', () => window.show());
    void window.loadURL(`${localOrigin}/${page}.html`).catch(() => undefined);
    return window;
  }

  async loadRemote(url: string): Promise<void> {
    await this.load(url);
  }

  async loadLocal(page: LocalPage): Promise<void> {
    await this.load(`${localOrigin}/${page}.html`);
  }

  setInsecureFlag(insecure: boolean): void {
    this.insecure = insecure;
    this.applyTitle();
  }

  private async load(url: string): Promise<void> {
    const window = this.window ?? this.create();
    try {
      await window.loadURL(url);
    } catch {
      // Reported through did-fail-load; a rejected promise here carries nothing more.
    }
  }

  /** Kiosk mode: shortcuts swallowed, closing refused until an administrator allowed leaving (spec DSK §12). */
  private applyKiosk(window: BrowserWindow): void {
    const kiosk = this.options.kiosk;
    if (kiosk === undefined) {
      return;
    }
    window.setMenuBarVisibility(false);
    window.webContents.on('before-input-event', (event, input) => {
      if (kiosk.onInput(input)) {
        event.preventDefault();
      }
    });
    window.on('close', (event) => {
      if (!kiosk.canClose()) {
        event.preventDefault();
      }
    });
    // Leaving full screen (OS gesture, Esc on an HTML full-screen element) puts the window back.
    window.on('leave-full-screen', () => {
      if (!kiosk.canClose() && !window.isDestroyed()) {
        window.setKiosk(true);
      }
    });
  }

  private applyTitle(): void {
    this.window?.setTitle(this.insecure ? `${this.pageTitle} — ${this.options.texts.insecure}` : this.pageTitle);
  }
}
