import { BrowserWindow, dialog } from 'electron';
import type { LocalPage, ShellWindow } from '../Shell.ts';
import { guardWebContents, localOrigin, secureWebPreferences, type ExternalLinks } from '../security/Hardening.ts';
import type { MainTexts } from '../texts.ts';

export interface WindowManagerOptions {
  preload: string;
  devTools: boolean;
  texts: MainTexts;
  activeOrigin: () => string | undefined;
  links: ExternalLinks;
  /** A main-frame load of the node UI failed (node down, certificate refused). */
  onLoadFailed: () => void;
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
      backgroundColor: '#0b0f14',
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
    contents.on('render-process-gone', (_event, details) => {
      this.options.log(`renderer gone: ${details.reason}`);
      if (details.reason !== 'clean-exit' && !window.isDestroyed()) {
        contents.reload();
        void dialog.showMessageBox(window, { type: 'warning', message: this.options.texts.crashed });
      }
    });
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
      backgroundColor: '#0b0f14',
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
    contents.on('render-process-gone', (_event, details) => {
      this.options.log(`secondary renderer gone: ${details.reason}`);
      if (details.reason !== 'clean-exit' && !window.isDestroyed()) {
        contents.reload();
      }
    });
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

  private applyTitle(): void {
    this.window?.setTitle(this.insecure ? `${this.pageTitle} — ${this.options.texts.insecure}` : this.pageTitle);
  }
}
