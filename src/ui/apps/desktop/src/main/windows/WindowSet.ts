import { events } from '../../shared/bridge.ts';
import type { JsonFiles } from '../system/files.ts';

export interface Rect {
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface DisplayLike {
  id: number;
  workArea: Rect;
}

/** Electron's `screen`, as far as the window set needs it. */
export interface ScreenLike {
  getAllDisplays(): DisplayLike[];
  getPrimaryDisplay(): DisplayLike;
  getDisplayMatching(rect: Rect): DisplayLike;
}

export type WindowEvent = 'focus' | 'show' | 'hide' | 'minimize' | 'restore' | 'moved' | 'resized' | 'closed';

/** A `BrowserWindow`, as far as the window set needs it (wrapped in main.ts; faked in tests). */
export interface WindowLike {
  readonly id: number;
  /** `webContents.id`: what IPC senders are matched against. */
  readonly contentsId: number;
  loadURL(url: string): Promise<void>;
  getBounds(): Rect;
  setBounds(bounds: Rect): void;
  isMinimized(): boolean;
  isVisible(): boolean;
  isFocused(): boolean;
  isDestroyed(): boolean;
  restore(): void;
  show(): void;
  focus(): void;
  /** Taskbar flash (Windows) / urgency hint (Linux). */
  flashFrame(flag: boolean): void;
  close(): void;
  /** `webContents.send`. */
  send(channel: string, ...args: unknown[]): void;
  on(event: WindowEvent, listener: () => void): void;
  /** The `close` event: `prevent()` keeps the window open (must be called synchronously). */
  onClose(listener: (prevent: () => void) => void): void;
}

/** `panel`: an undocked panel such as the alarm console; `workspace`: a full window of a workspace. */
export type WindowKind = 'panel' | 'workspace';

export interface OpenOptions {
  kind?: WindowKind;
  /** Index in the list of monitors (`screen.getAllDisplays()`); the main window's monitor otherwise. */
  monitor?: number;
}

/** The node UI the main window shows: secondary windows load the same origin and profile. */
export interface RemoteContext {
  profileId: string;
  /** The node UI URL for a route and window kind (`/app/desktop/?profile=…&window=panel#/alarms`). */
  appUrl(route: string, kind: WindowKind): string;
}

interface SavedWindow {
  route: string;
  kind: WindowKind;
  bounds: Rect;
  displayId: number;
}

interface SavedLayout {
  main?: { bounds: Rect; displayId: number };
  windows: SavedWindow[];
}

interface WindowsFile {
  version: 1;
  /** Keyed `<profile id>|<user key>`. */
  layouts: Record<string, SavedLayout>;
}

interface Entry {
  window: WindowLike;
  kind: WindowKind | 'main';
  route: string;
}

/** IPC events sent to the windows. */
export const windowEvents = events;

export interface WindowSetOptions {
  screen: ScreenLike;
  files: JsonFiles;
  /** `userData/windows.json`. */
  file: string;
  /** Creates a hardened, hidden-until-ready shell window with these bounds. */
  createWindow(kind: WindowKind, bounds: Rect): WindowLike;
  platform: 'win32' | 'darwin' | 'linux';
  /** macOS: bounce the dock icon. */
  bounceDock?(): void;
  /** "Close all windows?" when the main window closes while others are open. */
  confirmCloseAll(): Promise<boolean>;
  /** Shows an OS notification; `onClick` when the user clicks it. */
  showNotification(content: { title: string; body: string }, onClick: () => void): void;
  log?(message: string): void;
}

const defaultSize = { width: 1200, height: 800 };
const anonymous = '';

/**
 * The shell's windows (spec DSK §9): the main window and the windows the operation UI opens (undocked
 * panels, workspaces) on the same profile origin; their bounds and monitors, persisted per profile and
 * user; bring to front; OS notifications; and the sound leader, the most recently focused visible window.
 * Electron-free so it is unit-tested; main.ts wires the real windows, screen and notifications.
 */
export class WindowSet {
  private readonly options: WindowSetOptions;
  private main: Entry | undefined;
  private readonly others = new Map<number, Entry>();
  /** Window ids, least recently focused first. */
  private focusOrder: number[] = [];
  private remote: RemoteContext | undefined;
  private userKey = anonymous;
  private leaderId: number | undefined;
  private closingAll = false;

  constructor(options: WindowSetOptions) {
    this.options = options;
  }

  /** The main window, created by the window manager. */
  attachMain(window: WindowLike): void {
    this.main = { window, kind: 'main', route: '' };
    this.track(this.main);
    window.onClose((prevent) => {
      if (this.closingAll) {
        // Saved by closeAll() while the other windows were still open.
        return;
      }
      if (this.others.size === 0) {
        this.saveLayout();
        return;
      }
      prevent();
      void this.options.confirmCloseAll().then((closeAll) => {
        if (closeAll) {
          this.closeAll();
        }
      });
    });
  }

  /**
   * What the main window shows: a node UI (secondary windows may open) or a local page. Switching to
   * another profile or node closes the secondary windows (their origin would no longer be allowed).
   */
  setRemote(remote: RemoteContext | undefined): void {
    const changed =
      remote?.profileId !== this.remote?.profileId ||
      remote?.appUrl('/', 'panel') !== this.remote?.appUrl('/', 'panel');
    this.remote = remote;
    if (changed && this.others.size > 0) {
      this.options.log?.('windows: main window left its node, closing the other windows');
      this.closeOthers();
    }
  }

  /** Whether the IPC sender is one of the shell's windows. */
  has(contentsId: number): boolean {
    return this.entryOf(contentsId) !== undefined;
  }

  /** Opens a window on the main window's node (spec DSK §9 `openWindow`); undefined without a node UI. */
  open(route: string, options: OpenOptions = {}): WindowLike | undefined {
    const kind = options.kind ?? 'panel';
    const display = this.displayFor(options.monitor);
    const bounds = centred(defaultSize, display.workArea);
    const window = this.create(route, kind, bounds);
    this.saveLayout();
    return window;
  }

  /**
   * The user signed in on the main window: their saved main bounds and windows come back (DSK §9),
   * windows whose monitor disappeared on the primary monitor.
   */
  restore(userKey: string): void {
    this.userKey = userKey;
    if (this.remote === undefined) {
      return;
    }
    const layout = this.layouts()[this.key()];
    if (layout === undefined) {
      return;
    }
    if (layout.main !== undefined && this.main !== undefined) {
      this.main.window.setBounds(this.place(layout.main.bounds, layout.main.displayId));
    }
    if (this.others.size === 0) {
      for (const saved of layout.windows) {
        this.create(saved.route, saved.kind, this.place(saved.bounds, saved.displayId));
      }
    }
  }

  /** Restores, shows and focuses the sender's window; flashes / bounces when the OS refuses focus. */
  bringToFront(contentsId: number): void {
    const window = this.entryOf(contentsId)?.window;
    if (window !== undefined) {
      this.raise(window);
    }
  }

  /** An OS notification; a click brings the main window to front and opens `route` there (DSK §9). */
  notify(title: string, body: string, route: string | undefined): void {
    this.options.showNotification({ title, body }, () => {
      const main = this.main?.window;
      if (main === undefined || main.isDestroyed()) {
        return;
      }
      this.raise(main);
      if (route !== undefined) {
        main.send(windowEvents.navigate, route);
      }
    });
  }

  /** Tells every window of the client. */
  broadcast(channel: string, value: unknown): void {
    for (const entry of [this.main, ...this.others.values()]) {
      if (entry !== undefined && !entry.window.isDestroyed()) {
        entry.window.send(channel, value);
      }
    }
  }

  /** Whether the sender's window plays the alarm sounds. */
  isSoundLeader(contentsId: number): boolean {
    const entry = this.entryOf(contentsId);
    return entry !== undefined && entry.window.id === this.leaderId;
  }

  private create(route: string, kind: WindowKind, bounds: Rect): WindowLike | undefined {
    if (this.remote === undefined) {
      this.options.log?.('windows: no node UI to open a window on');
      return undefined;
    }
    const window = this.options.createWindow(kind, bounds);
    const entry: Entry = { window, kind, route };
    this.others.set(window.id, entry);
    this.track(entry);
    void window.loadURL(this.remote.appUrl(route, kind));
    return window;
  }

  private track(entry: Entry): void {
    const { window } = entry;
    this.focusOrder.push(window.id);
    window.on('focus', () => {
      this.focusOrder = [...this.focusOrder.filter((id) => id !== window.id), window.id];
      window.flashFrame(false);
      this.elect();
    });
    for (const event of ['show', 'hide', 'minimize', 'restore'] as const) {
      window.on(event, () => this.elect());
    }
    for (const event of ['moved', 'resized'] as const) {
      window.on(event, () => this.saveLayout());
    }
    window.on('closed', () => {
      this.focusOrder = this.focusOrder.filter((id) => id !== window.id);
      if (entry.kind === 'main') {
        this.main = undefined;
      } else {
        this.others.delete(window.id);
        if (!this.closingAll) {
          this.saveLayout();
        }
      }
      this.elect();
    });
    this.elect();
  }

  /** The most recently focused visible window leads; when none is visible, the most recently focused one. */
  private elect(): void {
    const live = this.focusOrder
      .map((id) => this.byId(id))
      .filter((window): window is WindowLike => window !== undefined && !window.isDestroyed());
    const visible = live.filter((window) => window.isVisible() && !window.isMinimized());
    const leader = (visible.length > 0 ? visible : live).at(-1);
    if (leader?.id === this.leaderId) {
      return;
    }
    this.leaderId = leader?.id;
    for (const window of live) {
      window.send(windowEvents.soundLeader, window.id === this.leaderId);
    }
  }

  private raise(window: WindowLike): void {
    if (window.isMinimized()) {
      window.restore();
    }
    window.show();
    window.focus();
    if (this.options.platform === 'darwin') {
      this.options.bounceDock?.();
    } else if (!window.isFocused()) {
      // Windows refuses focus to background apps: flash the taskbar button; Linux: urgency hint.
      window.flashFrame(true);
    }
  }

  private closeAll(): void {
    this.closingAll = true;
    this.saveLayout();
    this.closeOthers();
    this.main?.window.close();
  }

  private closeOthers(): void {
    for (const entry of [...this.others.values()]) {
      entry.window.close();
    }
  }

  private entryOf(contentsId: number): Entry | undefined {
    if (this.main?.window.contentsId === contentsId) {
      return this.main;
    }
    return [...this.others.values()].find((entry) => entry.window.contentsId === contentsId);
  }

  private byId(id: number): WindowLike | undefined {
    return this.main?.window.id === id ? this.main.window : this.others.get(id)?.window;
  }

  private displayFor(monitor: number | undefined): DisplayLike {
    const displays = this.options.screen.getAllDisplays();
    if (monitor !== undefined && monitor >= 0 && monitor < displays.length) {
      return displays[monitor] as DisplayLike;
    }
    const main = this.main?.window;
    return main === undefined || main.isDestroyed()
      ? this.options.screen.getPrimaryDisplay()
      : this.options.screen.getDisplayMatching(main.getBounds());
  }

  /** Saved bounds on their monitor, or centred on the primary monitor when that monitor is gone. */
  private place(bounds: Rect, displayId: number): Rect {
    const exists = this.options.screen.getAllDisplays().some((display) => display.id === displayId);
    return exists ? bounds : centred(bounds, this.options.screen.getPrimaryDisplay().workArea);
  }

  private key(): string {
    return `${this.remote?.profileId ?? ''}|${this.userKey}`;
  }

  private layouts(): Record<string, SavedLayout> {
    const file = this.options.files.read(this.options.file) as Partial<WindowsFile> | undefined;
    return file?.version === 1 && typeof file.layouts === 'object' && file.layouts !== null ? file.layouts : {};
  }

  private saveLayout(): void {
    if (this.remote === undefined) {
      return;
    }
    const describe = (window: WindowLike) => {
      const bounds = window.getBounds();
      return { bounds, displayId: this.options.screen.getDisplayMatching(bounds).id };
    };
    const main = this.main?.window;
    const layout: SavedLayout = {
      ...(main === undefined || main.isDestroyed() || main.isMinimized() ? {} : { main: describe(main) }),
      windows: [...this.others.values()]
        .filter((entry) => !entry.window.isDestroyed())
        .map((entry) => ({ route: entry.route, kind: entry.kind as WindowKind, ...describe(entry.window) })),
    };
    const previous = this.layouts()[this.key()];
    if (layout.main === undefined && previous?.main !== undefined) {
      layout.main = previous.main;
    }
    try {
      this.options.files.write(this.options.file, {
        version: 1,
        layouts: { ...this.layouts(), [this.key()]: layout },
      } satisfies WindowsFile);
    } catch (error) {
      this.options.log?.(`windows: cannot save the layout (${error instanceof Error ? error.message : 'error'})`);
    }
  }
}

/** `size` centred in `area`, shrunk to fit. */
export function centred(size: { width: number; height: number }, area: Rect): Rect {
  const width = Math.min(size.width, area.width);
  const height = Math.min(size.height, area.height);
  return {
    x: area.x + Math.round((area.width - width) / 2),
    y: area.y + Math.round((area.height - height) / 2),
    width,
    height,
  };
}

/** The secondary-window URL builder for a node UI URL (`/app/desktop/?profile=…`) the main window loaded. */
export function remoteFromAppUrl(appUrl: string): RemoteContext | undefined {
  let url: URL;
  try {
    url = new URL(appUrl);
  } catch {
    return undefined;
  }
  const profileId = url.searchParams.get('profile');
  if (profileId === null || profileId === '') {
    return undefined;
  }
  return {
    profileId,
    appUrl: (route, kind) => {
      const target = new URL(url.toString());
      target.searchParams.set('window', kind);
      target.hash = route;
      return target.toString();
    },
  };
}
