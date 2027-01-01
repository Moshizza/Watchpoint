import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { device, loc } from '../test-support/fixtures.ts';
import { renderOperation, type Handler } from '../test-support/harness.tsx';
import type { OperationPlatform } from '../platform.ts';
import { alarmsExtension } from './extension.tsx';
import type { AlarmItem } from './model.ts';
import { createSoundLeader } from './soundLeader.ts';
import { alarm, windowBus } from './test-utils.ts';

const base: Record<string, Handler> = {
  'GET /api/v1/locations': () => ({ items: [loc('loc-a', null, 'Campus')], nextCursor: null }),
  'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/devices': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/devices/{id}': ({ params }) => device(params['id'] ?? '', 'Front door'),
  'GET /api/v1/site': () => ({ id: 's', name: { default: 'Main' }, defaultTimezone: 'UTC', version: 1 }),
  'GET /api/v1/alarms/{id}': ({ params }) => ({
    alarm: alarm({ id: params['id'] ?? '', titleKey: 'alarms.title', titleArgs: { name: `Alarm ${params['id']}` } }),
    timeline: [],
  }),
};

function soundSpy() {
  const handles: { sound: string; loop: boolean; stop: ReturnType<typeof vi.fn> }[] = [];
  const playSound = vi.fn((sound: string, loop: boolean) => {
    const handle = { sound, loop, stop: vi.fn() };
    handles.push(handle);
    return handle;
  });
  const playing = () => handles.filter((h) => h.loop && h.stop.mock.calls.length === 0).map((h) => h.sound);
  return { playSound, handles, playing, played: () => handles.map((h) => `${h.sound}${h.loop ? ':loop' : ''}`) };
}

async function start(
  options: {
    platform?: Partial<OperationPlatform>;
    permissions?: string[];
    routes?: Record<string, Handler>;
    storage?: Record<string, string>;
    idleLockMs?: number;
    initialEntries?: string[];
    layout?: 'full' | 'panel';
    navigation?: { subscribe(listener: (route: string) => void): () => void };
  } = {},
) {
  const h = await renderOperation({
    signedIn: true,
    extensions: [alarmsExtension],
    initialEntries: options.initialEntries ?? ['/explore'],
    routes: {
      ...base,
      'GET /api/v1/me/permissions': () => ({ permissions: options.permissions ?? [] }),
      ...options.routes,
    },
    platform: { windowChannel: windowBus(), ...options.platform },
    ...(options.storage === undefined ? {} : { storage: options.storage }),
    ...(options.idleLockMs === undefined ? {} : { idleLockMs: options.idleLockMs }),
    ...(options.layout === undefined ? {} : { layout: options.layout }),
    ...(options.navigation === undefined ? {} : { navigation: options.navigation }),
  });
  await waitFor(() => expect(h.live.subscriptions.get('alarms')).toBeDefined());
  return h;
}

const snapshot = (h: Awaited<ReturnType<typeof start>>, items: AlarmItem[]) =>
  act(() => h.live.emitSnapshot('alarms', items, 1));

let sequence = 10;
const delta = (h: Awaited<ReturnType<typeof start>>, item: AlarmItem) =>
  act(() => h.live.emitDelta('alarms', item, sequence++));

/** Lets the provider's per-frame batching flush. */
const frame = () => act(() => new Promise((resolve) => setTimeout(resolve, 40)));

afterEach(() => {
  Reflect.deleteProperty(document, 'visibilityState');
});

describe('alarm sounds', () => {
  it('UIO-U-055 sound per priority band played on new alarm', async () => {
    const sounds = soundSpy();
    const h = await start({ platform: { playSound: sounds.playSound } });
    snapshot(h, [alarm({ id: 'old', band: 'high', priority: 150 })]);
    await frame();
    expect(sounds.played()).toEqual([]);
    delta(h, alarm({ id: 'm', band: 'medium', priority: 400 }));
    await waitFor(() => expect(sounds.played()).toEqual(['medium']));
    delta(h, alarm({ id: 'i', band: 'info', priority: 950 }));
    await frame();
    delta(h, alarm({ id: 'l', band: 'low', priority: 700 }));
    await waitFor(() => expect(sounds.played()).toEqual(['medium', 'low']));
    delta(h, alarm({ id: 'hi', band: 'high', priority: 120 }));
    await waitFor(() => expect(sounds.played()).toEqual(['medium', 'low', 'high']));
  });

  it('UIO-U-056 critical sound loops until acknowledged; restarts on new critical', async () => {
    const sounds = soundSpy();
    const h = await start({ platform: { playSound: sounds.playSound } });
    const first = alarm({ id: 'c1', band: 'critical', priority: 10 });
    snapshot(h, [first]);
    await waitFor(() => expect(sounds.playing()).toEqual(['critical']));
    const loop1 = sounds.handles[0];
    delta(h, alarm({ id: 'c2', band: 'critical', priority: 20 }));
    await waitFor(() => expect(loop1?.stop).toHaveBeenCalled());
    expect(sounds.playing()).toEqual(['critical']);
    expect(sounds.handles).toHaveLength(2);
    delta(h, { ...first, state: 'acknowledged' });
    await frame();
    expect(sounds.playing()).toEqual(['critical']);
    delta(h, alarm({ id: 'c2', band: 'critical', priority: 20, state: 'acknowledged' }));
    await waitFor(() => expect(sounds.playing()).toEqual([]));
  });

  it('UIO-U-213 one press of mute is told to the service once; the sound is off also when that fails', async () => {
    const told: unknown[] = [];
    const keys: (string | null)[] = [];
    const sounds = soundSpy();
    const h = await start({
      platform: { playSound: sounds.playSound },
      permissions: ['alarms.mute'],
      routes: {
        'POST /api/v1/alarms/sound/mute': ({ body, request }) => {
          told.push(body);
          keys.push(request.headers.get('Idempotency-Key'));
          throw new TypeError('Failed to fetch');
        },
      },
    });
    snapshot(h, [alarm({ id: 'c', band: 'critical', priority: 5 })]);
    await waitFor(() => expect(sounds.playing()).toEqual(['critical']));
    fireEvent.click(await screen.findByTestId('alarm-mute'));
    expect(await screen.findByTestId('alarm-muted')).toBeTruthy();
    expect(sounds.playing()).toEqual([]);
    await waitFor(() => expect(told).toEqual([{ durationSeconds: 300 }]));
    await frame();
    expect(told).toHaveLength(1);
    expect(screen.getByTestId('alarm-muted')).toBeTruthy();

    // Pressed again after an answer that was lost: another press, not a repeat of the first.
    fireEvent.click(screen.getByRole('button', { name: 'Unmute' }));
    fireEvent.click(await screen.findByTestId('alarm-mute'));
    await waitFor(() => expect(told).toHaveLength(2));
    expect(keys[0]).toBeTruthy();
    expect(keys[1]).toBeTruthy();
    expect(keys[1]).not.toBe(keys[0]);
  });

  it('UIO-U-057 mute 5 min requires permission; indicator shown', async () => {
    const sounds = soundSpy();
    const without = await start({ platform: { playSound: sounds.playSound } });
    snapshot(without, []);
    await frame();
    expect(screen.queryByTestId('alarm-mute')).toBeNull();
    without.unmount();

    const h = await start({ platform: { playSound: sounds.playSound }, permissions: ['alarms.mute'] });
    snapshot(h, [alarm({ id: 'c', band: 'critical', priority: 5 })]);
    await waitFor(() => expect(sounds.playing()).toEqual(['critical']));
    fireEvent.click(await screen.findByTestId('alarm-mute'));
    expect(await screen.findByTestId('alarm-muted')).toBeTruthy();
    expect(sounds.playing()).toEqual([]);
    expect(Number(h.storage.get('wp.user-1.alarms.mutedUntil'))).toBeGreaterThan(Date.now() + 4 * 60_000);
    delta(h, alarm({ id: 'm', band: 'medium', priority: 400 }));
    await frame();
    expect(sounds.played()).toEqual(['critical:loop']);
    fireEvent.click(screen.getByTestId('alarm-unmute'));
    await waitFor(() => expect(sounds.playing()).toEqual(['critical']));
    h.unmount();

    // A mute set from another window still shows its indicator, even without the permission.
    await start({ storage: { 'wp.user-1.alarms.mutedUntil': String(Date.now() + 60_000) } });
    expect(await screen.findByTestId('alarm-muted')).toBeTruthy();
    expect(screen.queryByTestId('alarm-unmute')).toBeNull();
  });
});

/** Serious and critical axe violations of the top bar and the sound strip (contrast is the tokens' own test). */
async function violations() {
  const targets = [screen.getByTestId('app-shell-header'), ...screen.queryAllByRole('status')];
  const results = await axe.run(targets, { rules: { 'color-contrast': { enabled: false } } });
  return results.violations
    .filter((v) => v.impact === 'serious' || v.impact === 'critical')
    .map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
}

describe('alarm sound controls', () => {
  it('UIO-U-107 mute in the top bar; muted or blocked is a strip outside the scrolling content', async () => {
    await start({ platform: { kind: 'web' }, permissions: ['alarms.mute'] });
    const header = screen.getByTestId('app-shell-header');
    const content = screen.getByTestId('app-shell-content');
    // Blocked: one strip, not in the header and not in the content, with both buttons.
    const strip = await screen.findByTestId('alarm-sound-bar');
    await within(strip).findByTestId('alarm-mute');
    expect(header.contains(strip)).toBe(false);
    expect(content.contains(strip)).toBe(false);
    expect(within(strip).getByTestId('alarm-sound-enable')).toBeTruthy();

    // Sounds enabled: the strip goes, the mute button is the top bar's.
    fireEvent.click(screen.getByTestId('alarm-sound-enable'));
    await waitFor(() => expect(header.contains(screen.getByTestId('alarm-mute'))).toBe(true));
    expect(screen.getAllByTestId('alarm-sound-bar')).toHaveLength(1);

    // Muted: the strip is back and the top bar has no sound control.
    fireEvent.click(screen.getByTestId('alarm-mute'));
    const muted = await screen.findByTestId('alarm-muted');
    expect(header.contains(muted)).toBe(false);
    expect(content.contains(muted)).toBe(false);
    expect(muted.closest('[role="status"]')).toBeTruthy();
    expect(screen.queryByTestId('alarm-mute')).toBeNull();
  });

  it('UIO-U-108 sound controls in a panel window; accessibility checks (axe)', async () => {
    const panel = await start({ permissions: ['alarms.mute'], layout: 'panel', initialEntries: ['/alarms'] });
    fireEvent.click(await screen.findByTestId('alarm-mute'));
    expect(await screen.findByTestId('alarm-muted')).toBeTruthy();
    panel.unmount();

    await start({ platform: { kind: 'web' }, permissions: ['alarms.mute'] });
    await screen.findByTestId('alarm-mute');
    expect(await violations()).toEqual([]); // blocked
    fireEvent.click(screen.getByTestId('alarm-sound-enable'));
    await waitFor(() => expect(screen.queryByTestId('alarm-sound-enable')).toBeNull());
    expect(await violations()).toEqual([]); // playing
    fireEvent.click(screen.getByTestId('alarm-mute'));
    await screen.findByTestId('alarm-muted');
    expect(await violations()).toEqual([]); // muted
  });
});

describe('alarm pop-ups', () => {
  it('UIO-U-058 pop-up: desktop bringToFront and details opened for >= threshold', async () => {
    const bringToFront = vi.fn();
    const h = await start({ platform: { bringToFront } });
    snapshot(h, []);
    await frame();
    delta(h, alarm({ id: 'm', band: 'medium', priority: 400 }));
    await frame();
    expect(bringToFront).not.toHaveBeenCalled();
    expect(screen.queryByTestId('details-title')).toBeNull();
    delta(h, alarm({ id: 'h', band: 'high', priority: 150, titleKey: 'alarms.title', titleArgs: { name: 'Alarm h' } }));
    await waitFor(() => expect(bringToFront).toHaveBeenCalledTimes(1));
    expect((await screen.findByTestId('details-title')).textContent).toContain('Alarm h');
    h.unmount();

    // The threshold is a user preference.
    const lower = vi.fn();
    const g = await start({ platform: { bringToFront: lower }, storage: { 'wp.user-1.alarms.popupBand': '"medium"' } });
    snapshot(g, []);
    await frame();
    delta(g, alarm({ id: 'm2', band: 'medium', priority: 400 }));
    await waitFor(() => expect(lower).toHaveBeenCalledTimes(1));
  });

  it('UIO-U-059 pop-up: OS notification when in background', async () => {
    const showOsNotification = vi.fn();
    Object.defineProperty(document, 'visibilityState', { value: 'hidden', configurable: true });
    const h = await start({ platform: { kind: 'web', showOsNotification } });
    snapshot(h, []);
    await frame();
    delta(
      h,
      alarm({ id: 'x', band: 'critical', priority: 3, titleKey: 'alarms.title', titleArgs: { name: 'Door forced' } }),
    );
    await waitFor(() => expect(showOsNotification).toHaveBeenCalledTimes(1));
    const [title, , route] = showOsNotification.mock.calls[0] as [string, string, string];
    expect(title.replace(/[⁨⁩]/g, '')).toBe('Critical alarm: Door forced');
    expect(route).toBe('/alarms/x');
    expect(screen.queryByTestId('details-title')).toBeNull();
  });

  it('UIO-U-151 the OS notification of a locked screen says that there is an alarm, not which', async () => {
    const showOsNotification = vi.fn();
    Object.defineProperty(document, 'visibilityState', { value: 'hidden', configurable: true });
    const h = await start({ platform: { kind: 'web', showOsNotification }, idleLockMs: 100 });
    snapshot(h, []);
    await screen.findByRole('dialog', { name: 'Session locked' }, { timeout: 2_000 });
    delta(h, alarm({ id: 'x', band: 'critical', titleKey: 'alarms.title', titleArgs: { name: 'Door forced' } }));
    await waitFor(() => expect(showOsNotification).toHaveBeenCalledTimes(1));
    expect(showOsNotification.mock.calls[0]).toEqual([
      'There is a new alarm. Unlock Watchpoint to see it.',
      '',
      '/alarms/x',
    ]);
  });

  it('UIO-U-151 nor does the title of a hidden tab, also when the lock comes while it flashes', async () => {
    document.title = 'Watchpoint';
    const told = 'There is a new alarm. Unlock Watchpoint to see it.';
    const titles = new Set<string>();
    Object.defineProperty(document, 'visibilityState', { value: 'hidden', configurable: true });
    const h = await start({ platform: { kind: 'web' }, idleLockMs: 1_000 });
    snapshot(h, []);
    delta(h, alarm({ id: 'x', band: 'critical', titleKey: 'alarms.title', titleArgs: { name: 'Door forced' } }));
    await waitFor(() => expect(document.title).toContain('Door forced'));
    await screen.findByRole('dialog', { name: 'Session locked' }, { timeout: 4_000 });
    expect(document.title).toBe(told);
    delta(h, alarm({ id: 'y', band: 'critical', titleKey: 'alarms.title', titleArgs: { name: 'Gate forced' } }));
    const watch = setInterval(() => titles.add(document.title), 20);
    await waitFor(() => expect(titles).toEqual(new Set(['Watchpoint', told])), { timeout: 3_000 });
    clearInterval(watch);
    h.unmount();
    expect(document.title).toBe('Watchpoint');
  }, 12_000);

  it('UIO-U-060 web autoplay banner until first interaction', async () => {
    const sounds = soundSpy();
    const h = await start({ platform: { kind: 'web', playSound: sounds.playSound } });
    snapshot(h, []);
    expect((await screen.findByTestId('alarm-sound-enable')).textContent).toBe('Click to enable alarm sounds');
    delta(h, alarm({ id: 'm', band: 'medium', priority: 400 }));
    await frame();
    expect(sounds.played()).toEqual([]);
    // The page must not move while a click is on its way to a button.
    act(() => {
      fireEvent.pointerDown(document.body);
    });
    await frame();
    expect(screen.queryByTestId('alarm-sound-enable')).not.toBeNull();
    act(() => {
      fireEvent.click(document.body);
    });
    await waitFor(() => expect(screen.queryByTestId('alarm-sound-enable')).toBeNull());
    delta(h, alarm({ id: 'l', band: 'low', priority: 700 }));
    await waitFor(() => expect(sounds.played()).toEqual(['low']));
  });
});

describe('sound leader', () => {
  it('UIO-U-061 single sound leader among windows', async () => {
    // The election itself: the oldest window leads; when it leaves, the next oldest takes over.
    const bus = windowBus();
    let clock = 1000;
    const now = () => clock;
    const a = createSoundLeader({ channel: bus(), id: 'a', now });
    clock = 2000;
    const b = createSoundLeader({ channel: bus(), id: 'b', now });
    clock = 3000;
    const c = createSoundLeader({ channel: bus(), id: 'c', now });
    expect([a.isLeader(), b.isLeader(), c.isLeader()]).toEqual([true, false, false]);
    const changed = vi.fn();
    b.subscribe(changed);
    a.dispose();
    expect([b.isLeader(), c.isLeader()]).toEqual([true, false]);
    expect(changed).toHaveBeenCalledTimes(1);
    b.dispose();
    c.dispose();

    // A window that disappears without saying goodbye is dropped after missed heartbeats.
    vi.useFakeTimers();
    try {
      const quiet = windowBus();
      const ghostChannel = quiet();
      ghostChannel.postMessage({ type: 'hello', id: 'ghost', since: 0 });
      const d = createSoundLeader({ channel: quiet(), id: 'd', heartbeatMs: 100 });
      ghostChannel.postMessage({ type: 'alive', id: 'ghost', since: 0 });
      expect(d.isLeader()).toBe(false);
      vi.advanceTimersByTime(500);
      expect(d.isLeader()).toBe(true);
      d.dispose();
    } finally {
      vi.useRealTimers();
    }

    // In the app: a window that is not the leader plays nothing until the leader closes.
    const shared = windowBus();
    const older = createSoundLeader({ channel: shared(), id: 'older', now: () => 0 });
    const sounds = soundSpy();
    const h = await start({ platform: { playSound: sounds.playSound, windowChannel: shared } });
    snapshot(h, []);
    await frame();
    delta(h, alarm({ id: 'm', band: 'medium', priority: 400 }));
    await frame();
    expect(sounds.played()).toEqual([]);
    act(() => older.dispose());
    delta(h, alarm({ id: 'l', band: 'low', priority: 700 }));
    await waitFor(() => expect(sounds.played()).toEqual(['low']));
  });
});

describe('undocked console', () => {
  it('UIO-U-066 undocked console window (desktop adapter)', async () => {
    const openInNewWindow = vi.fn();
    await start({ platform: { openInNewWindow } });
    fireEvent.click(await screen.findByTestId('alarm-undock'));
    expect(openInNewWindow).toHaveBeenCalledWith('/alarms');
  });

  it('UIO-U-066 the /alarms route shows the console without an undock button', async () => {
    const h = await start({ platform: { openInNewWindow: vi.fn() }, initialEntries: ['/alarms'] });
    const page = await screen.findByTestId('alarms-page');
    expect(within(page).getByTestId('alarm-console')).toBeTruthy();
    expect(within(page).queryByTestId('alarm-undock')).toBeNull();
    snapshot(h, [alarm({ id: 'q', priority: 150 })]);
    await waitFor(() => expect(within(page).getAllByTestId('alarm-row')).toHaveLength(1));
  });
});

describe('desktop shell hooks (DSK §9)', () => {
  it('DSK-U-026 the host decides the sound leader when it provides one', async () => {
    const listeners = new Set<() => void>();
    let leader = false;
    const soundLeadership = {
      isLeader: () => leader,
      subscribe: (listener: () => void) => {
        listeners.add(listener);
        return () => listeners.delete(listener);
      },
    };
    const windowChannel = vi.fn(windowBus());
    const sounds = soundSpy();
    const h = await start({ platform: { playSound: sounds.playSound, soundLeadership, windowChannel } });
    expect(windowChannel).not.toHaveBeenCalledWith('watchpoint.alarm-sound');
    snapshot(h, []);
    await frame();
    delta(h, alarm({ id: 'm', band: 'medium', priority: 400 }));
    await frame();
    expect(sounds.played()).toEqual([]);
    act(() => {
      leader = true;
      for (const listener of listeners) {
        listener();
      }
    });
    delta(h, alarm({ id: 'l', band: 'low', priority: 700 }));
    await waitFor(() => expect(sounds.played()).toEqual(['low']));
  });

  it('DSK-U-025 a navigation request from the host opens the route in the active tab', async () => {
    const listeners = new Set<(route: string) => void>();
    const navigation = {
      subscribe: (listener: (route: string) => void) => {
        listeners.add(listener);
        return () => listeners.delete(listener);
      },
    };
    await start({ navigation });
    await waitFor(() => expect(listeners.size).toBe(1));
    act(() => {
      for (const listener of listeners) {
        listener('/alarms/a7');
      }
    });
    expect((await screen.findByTestId('alarm-page')).textContent).toBeDefined();
    await waitFor(() => expect(screen.getByTestId('details-title').textContent).toContain('Alarm a7'));
  });

  it('DSK-U-029 a panel window shows its route without the shell chrome', async () => {
    const h = await start({ layout: 'panel', initialEntries: ['/alarms'] });
    const frame = await screen.findByTestId('panel-frame');
    expect(within(frame).getByTestId('alarms-page')).toBeTruthy();
    expect(screen.getAllByTestId('alarm-console')).toHaveLength(1);
    expect(screen.queryByTestId('alarm-undock')).toBeNull();
    snapshot(h, [alarm({ id: 'q', priority: 150 })]);
    await waitFor(() => expect(within(frame).getAllByTestId('alarm-row')).toHaveLength(1));
  });
});

describe('UIO-U-153 which window tells of the alarms', () => {
  it('UIO-U-153 the fittest leads before the oldest, and a change is known at once', () => {
    const bus = windowBus();
    const ranks = { a: 4, b: 2 };
    const a = createSoundLeader({ channel: bus(), id: 'a', now: () => 1, rank: () => ranks.a });
    const b = createSoundLeader({ channel: bus(), id: 'b', now: () => 2, rank: () => ranks.b });
    const leaders = () => [a.isLeader(), b.isLeader()];
    expect(leaders()).toEqual([false, true]);
    ranks.a = 0;
    a.update();
    expect(leaders()).toEqual([true, false]);
    // The page goes away without the end of its components; back from the page cache it takes part again.
    a.leave();
    expect(b.isLeader()).toBe(true);
    a.update();
    expect(leaders()).toEqual([true, false]);
    a.dispose();
    b.dispose();
  });

  it('UIO-U-153 a hidden tab whose timers sleep stays known while it answers', () => {
    vi.useFakeTimers();
    try {
      const bus = windowBus();
      const sleeping = createSoundLeader({ channel: bus(), id: 'old', now: () => 1, heartbeatMs: 60_000 });
      const awake = createSoundLeader({ channel: bus(), id: 'new', now: () => 2 });
      const changed = vi.fn();
      awake.subscribe(changed);
      vi.advanceTimersByTime(59_000);
      expect([sleeping.isLeader(), awake.isLeader()]).toEqual([true, false]);
      expect(changed).not.toHaveBeenCalled();
      sleeping.dispose();
      expect(awake.isLeader()).toBe(true);
      awake.dispose();
    } finally {
      vi.useRealTimers();
    }
  });

  it('UIO-U-153 a tab without live data leaves it to one that has it', async () => {
    const shared = windowBus();
    const other = createSoundLeader({ channel: shared(), id: 'other', rank: () => 3 });
    const h = await start({ platform: { windowChannel: shared } });
    expect(other.isLeader()).toBe(true);
    snapshot(h, []);
    await frame();
    expect(other.isLeader()).toBe(false);
    act(() => h.liveStatus.set('disconnected'));
    expect(other.isLeader()).toBe(true);
    other.dispose();
  });
});

describe('UIO-U-154 mute in another window', () => {
  it('UIO-U-154 silences the window that plays', async () => {
    const sounds = soundSpy();
    const h = await start({ platform: { playSound: sounds.playSound } });
    snapshot(h, [alarm({ id: 'c', band: 'critical', priority: 5 })]);
    await waitFor(() => expect(sounds.playing()).toEqual(['critical']));
    const mute = (until: number) =>
      act(() => {
        h.storage.set('wp.user-1.alarms.mutedUntil', String(until));
        window.dispatchEvent(new Event('storage'));
      });
    mute(Date.now() + 60_000);
    expect(sounds.playing()).toEqual([]);
    expect(screen.getByTestId('alarm-muted')).toBeTruthy();
    mute(0);
    expect(sounds.playing()).toEqual(['critical']);
  });
});
