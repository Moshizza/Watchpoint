import { describe, expect, it, vi } from 'vitest';
import { memoryJsonFiles } from '../system/files.ts';
import {
  windowEvents,
  WindowSet,
  type DisplayLike,
  type Rect,
  type WindowEvent,
  type WindowKind,
  type WindowLike,
} from './WindowSet.ts';

class FakeWindow implements WindowLike {
  static next = 1;
  readonly id = FakeWindow.next++;
  readonly contentsId = this.id + 100;
  url = '';
  bounds: Rect;
  minimized = false;
  visible = true;
  focused = false;
  destroyed = false;
  /** Whether the OS grants focus (Windows refuses it to background apps). */
  grantsFocus = true;
  flashing = false;
  readonly sent: [string, ...unknown[]][] = [];
  readonly calls: string[] = [];
  private readonly listeners = new Map<string, (() => void)[]>();
  private closeListeners: ((prevent: () => void) => void)[] = [];

  constructor(
    bounds: Rect,
    readonly kind: WindowKind | 'main',
  ) {
    this.bounds = bounds;
  }

  loadURL(url: string) {
    this.url = url;
    return Promise.resolve();
  }
  getBounds() {
    return this.bounds;
  }
  setBounds(bounds: Rect) {
    this.bounds = bounds;
  }
  isMinimized() {
    return this.minimized;
  }
  isVisible() {
    return this.visible;
  }
  isFocused() {
    return this.focused;
  }
  isDestroyed() {
    return this.destroyed;
  }
  restore() {
    this.calls.push('restore');
    this.minimized = false;
    this.emit('restore');
  }
  show() {
    this.calls.push('show');
    this.visible = true;
  }
  focus() {
    this.calls.push('focus');
    if (this.grantsFocus) {
      this.focused = true;
      this.emit('focus');
    }
  }
  flashFrame(flag: boolean) {
    this.flashing = flag;
  }
  close() {
    let prevented = false;
    for (const listener of this.closeListeners) {
      listener(() => {
        prevented = true;
      });
    }
    if (!prevented) {
      this.destroyed = true;
      this.emit('closed');
    }
  }
  send(channel: string, ...args: unknown[]) {
    this.sent.push([channel, ...args]);
  }
  on(event: WindowEvent, listener: () => void) {
    this.listeners.set(event, [...(this.listeners.get(event) ?? []), listener]);
  }
  onClose(listener: (prevent: () => void) => void) {
    this.closeListeners.push(listener);
  }
  emit(event: WindowEvent) {
    for (const listener of this.listeners.get(event) ?? []) {
      listener();
    }
  }
  minimize() {
    this.minimized = true;
    this.emit('minimize');
  }
  leaderFlag(): unknown {
    return this.sent.filter(([channel]) => channel === windowEvents.soundLeader).at(-1)?.[1];
  }
}

const left: DisplayLike = { id: 1, workArea: { x: 0, y: 0, width: 1920, height: 1040 } };
const right: DisplayLike = { id: 2, workArea: { x: 1920, y: 0, width: 2560, height: 1400 } };

function setup(
  options: { displays?: DisplayLike[]; files?: ReturnType<typeof memoryJsonFiles>; confirm?: boolean } = {},
) {
  let displays = options.displays ?? [left, right];
  const files = options.files ?? memoryJsonFiles();
  const created: FakeWindow[] = [];
  const notifications: { title: string; body: string; click: () => void }[] = [];
  const bounceDock = vi.fn();
  const confirmCloseAll = vi.fn(() => Promise.resolve(options.confirm ?? true));
  const screen = {
    getAllDisplays: () => displays,
    getPrimaryDisplay: () => displays[0] as DisplayLike,
    getDisplayMatching: (rect: Rect) =>
      displays.find((d) => rect.x >= d.workArea.x && rect.x < d.workArea.x + d.workArea.width) ??
      (displays[0] as DisplayLike),
  };
  const set = new WindowSet({
    screen,
    files,
    file: 'windows.json',
    createWindow: (kind, bounds) => {
      const window = new FakeWindow(bounds, kind);
      created.push(window);
      return window;
    },
    platform: 'win32',
    bounceDock,
    confirmCloseAll,
    showNotification: (content, click) => notifications.push({ ...content, click }),
  });
  const main = new FakeWindow({ x: 100, y: 100, width: 1440, height: 900 }, 'main');
  set.attachMain(main);
  const remote = (origin = 'https://node-a.test') => ({
    profileId: 'p1',
    appUrl: (route: string, kind: WindowKind) => `${origin}/app/desktop/?profile=p1&window=${kind}#${route}`,
  });
  set.setRemote(remote());
  return {
    set,
    main,
    created,
    files,
    notifications,
    bounceDock,
    confirmCloseAll,
    remote,
    setDisplays: (next: DisplayLike[]) => {
      displays = next;
    },
  };
}

describe('desktop windows', () => {
  it('DSK-U-021 openWindow creates window on requested monitor with same origin', () => {
    const { set, created } = setup();
    const window = set.open('/alarms', { kind: 'panel', monitor: 1 }) as FakeWindow;
    expect(created).toEqual([window]);
    expect(window.url).toBe('https://node-a.test/app/desktop/?profile=p1&window=panel#/alarms');
    // Centred in the second monitor's work area.
    expect(window.bounds).toEqual({ x: 1920 + 680, y: 300, width: 1200, height: 800 });
    expect(set.has(window.contentsId)).toBe(true);
    // No monitor: the main window's monitor; unknown index: same.
    const other = set.open('/explore', { kind: 'workspace', monitor: 7 }) as FakeWindow;
    expect(other.bounds.x).toBeLessThan(1920);
    expect(other.url).toContain('window=workspace#/explore');
  });

  it('DSK-U-021 no window without a node UI, and leaving the node closes the windows', () => {
    const { set, created, remote } = setup();
    const window = set.open('/alarms') as FakeWindow;
    set.setRemote(remote('https://node-b.test'));
    expect(window.destroyed).toBe(true);
    set.setRemote(undefined);
    expect(set.open('/alarms')).toBeUndefined();
    expect(created).toHaveLength(1);
  });

  it('DSK-U-022 window bounds persisted and restored; missing monitor → primary', () => {
    const first = setup();
    first.set.restore('user-1');
    const panel = first.set.open('/alarms', { monitor: 1 }) as FakeWindow;
    panel.bounds = { x: 2000, y: 50, width: 900, height: 600 };
    panel.emit('moved');
    first.main.bounds = { x: 10, y: 20, width: 1500, height: 950 };
    first.main.emit('resized');
    const saved = first.files.read('windows.json') as { layouts: Record<string, unknown> };
    expect(Object.keys(saved.layouts)).toEqual(['p1|user-1']);

    // Next start, same monitors: same bounds.
    const second = setup({ files: first.files });
    second.set.restore('user-1');
    expect(second.main.bounds).toEqual({ x: 10, y: 20, width: 1500, height: 950 });
    expect(second.created.map((w) => [w.url, w.bounds])).toEqual([
      ['https://node-a.test/app/desktop/?profile=p1&window=panel#/alarms', { x: 2000, y: 50, width: 900, height: 600 }],
    ]);

    // Another user of the same profile gets nothing back.
    const other = setup({ files: first.files });
    other.set.restore('user-2');
    expect(other.created).toEqual([]);

    // The second monitor is gone: the panel comes back centred on the primary one.
    const third = setup({ files: first.files, displays: [left] });
    third.set.restore('user-1');
    expect(third.created[0]?.bounds).toEqual({ x: 510, y: 220, width: 900, height: 600 });
  });

  it('DSK-U-022 a window the user closes is not restored', () => {
    const first = setup();
    first.set.restore('user-1');
    (first.set.open('/alarms') as FakeWindow).close();
    const second = setup({ files: first.files });
    second.set.restore('user-1');
    expect(second.created).toEqual([]);
  });

  it('DSK-U-023 closing main window asks to close all', async () => {
    const declined = setup({ confirm: false });
    const kept = declined.set.open('/alarms') as FakeWindow;
    declined.main.close();
    await Promise.resolve();
    expect(declined.confirmCloseAll).toHaveBeenCalledTimes(1);
    expect(declined.main.destroyed).toBe(false);
    expect(kept.destroyed).toBe(false);

    const accepted = setup({ confirm: true });
    accepted.set.restore('user-1');
    const panel = accepted.set.open('/alarms') as FakeWindow;
    accepted.main.close();
    await vi.waitFor(() => expect(accepted.main.destroyed).toBe(true));
    expect(panel.destroyed).toBe(true);
    // The windows open when the user chose "close all" come back next time.
    const next = setup({ files: accepted.files });
    next.set.restore('user-1');
    expect(next.created).toHaveLength(1);

    // Alone, the main window closes without asking.
    const alone = setup();
    alone.main.close();
    expect(alone.confirmCloseAll).not.toHaveBeenCalled();
    expect(alone.main.destroyed).toBe(true);
  });

  it('DSK-U-024 bringToFront restores and focuses', () => {
    const { set, main, bounceDock } = setup();
    main.minimize();
    set.bringToFront(main.contentsId);
    expect(main.calls).toEqual(['restore', 'show', 'focus']);
    expect(main.focused).toBe(true);
    expect(main.flashing).toBe(false);

    // Focus refused by the OS: the taskbar button flashes until the user focuses the window.
    main.focused = false;
    main.grantsFocus = false;
    set.bringToFront(main.contentsId);
    expect(main.flashing).toBe(true);
    main.grantsFocus = true;
    main.focus();
    expect(main.flashing).toBe(false);
    expect(bounceDock).not.toHaveBeenCalled();
  });

  it('DSK-U-024 macOS bounces the dock', () => {
    const files = memoryJsonFiles();
    const bounceDock = vi.fn();
    const set = new WindowSet({
      screen: { getAllDisplays: () => [left], getPrimaryDisplay: () => left, getDisplayMatching: () => left },
      files,
      file: 'windows.json',
      createWindow: (kind, bounds) => new FakeWindow(bounds, kind),
      platform: 'darwin',
      bounceDock,
      confirmCloseAll: () => Promise.resolve(true),
      showNotification: () => undefined,
    });
    const main = new FakeWindow({ x: 0, y: 0, width: 800, height: 600 }, 'main');
    set.attachMain(main);
    set.bringToFront(main.contentsId);
    expect(bounceDock).toHaveBeenCalledTimes(1);
  });

  it('DSK-U-025 notifications click navigates', () => {
    const { set, main, notifications } = setup();
    main.minimize();
    set.notify('Critical alarm: Door forced', 'Active', '/alarms/a1');
    expect(notifications.map((n) => [n.title, n.body])).toEqual([['Critical alarm: Door forced', 'Active']]);
    expect(main.sent.filter(([c]) => c === windowEvents.navigate)).toEqual([]);
    notifications[0]?.click();
    expect(main.minimized).toBe(false);
    expect(main.focused).toBe(true);
    expect(main.sent.filter(([c]) => c === windowEvents.navigate)).toEqual([[windowEvents.navigate, '/alarms/a1']]);
  });

  it('DSK-U-026 sound leadership single leader, transfer on focus', () => {
    const { set, main } = setup();
    main.focus();
    expect(set.isSoundLeader(main.contentsId)).toBe(true);
    const panel = set.open('/alarms') as FakeWindow;
    panel.focus();
    const leaders = () => [main, panel].filter((w) => set.isSoundLeader(w.contentsId)).map((w) => w.kind);
    expect(leaders()).toEqual(['panel']);
    expect([main.leaderFlag(), panel.leaderFlag()]).toEqual([false, true]);

    main.focus();
    expect(leaders()).toEqual(['main']);
    expect([main.leaderFlag(), panel.leaderFlag()]).toEqual([true, false]);

    // A minimised window is skipped while a visible one exists…
    main.minimize();
    expect(leaders()).toEqual(['panel']);
    // …and when every window is minimised, the most recently focused one still plays.
    panel.minimize();
    expect(leaders()).toEqual(['main']);

    // Closing the leader hands over.
    main.restore();
    panel.restore();
    main.focus();
    panel.focus();
    panel.close();
    expect(leaders()).toEqual(['main']);
    expect(set.isSoundLeader(12345)).toBe(false);
  });
});
