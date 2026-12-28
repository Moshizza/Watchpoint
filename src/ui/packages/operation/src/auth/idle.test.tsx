import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { IdleState, IdleStore } from '../platform.ts';
import { type HarnessOptions, memoryStorage, problem, renderOperation, tokens } from '../test-support/harness.tsx';
import { storageIdleStore } from './idle.ts';

const idleKey = 'wp.user-1.idle';
const minute = 60_000;

/** What the shell keeps: the same for every window that is given it. */
function sharedStore(initial?: IdleState) {
  const storage = memoryStorage(initial === undefined ? {} : { [idleKey]: JSON.stringify(initial) });
  const kept = storageIdleStore(storage);
  const listeners = new Set<(state: IdleState) => void>();
  const power = new Set<(awake: boolean) => void>();
  const state = () => JSON.parse(storage.get(idleKey) ?? 'null') as IdleState;
  const tell = () => {
    listeners.forEach((listener) => {
      listener(state());
    });
  };
  const store: IdleStore = {
    load: kept.load,
    input(user, at) {
      kept.input(user, at);
      tell();
    },
    async lock(user, last) {
      const now = await kept.lock(user, last);
      tell();
      return now;
    },
    async open(user, at) {
      await kept.open(user, at);
      tell();
    },
    subscribe(_user, listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    onPower(listener) {
      power.add(listener);
      return () => power.delete(listener);
    },
  };
  return {
    store,
    state,
    power: (awake: boolean) => {
      power.forEach((listener) => {
        listener(awake);
      });
    },
  };
}

const open = (options: HarnessOptions = {}) =>
  renderOperation({
    signedIn: true,
    idleLockMs: minute,
    initialEntries: ['/explore'],
    ...options,
    routes: { 'GET /api/v1/locations': () => ({ items: [], nextCursor: null }), ...options.routes },
  });
const lock = () => screen.queryByRole('dialog', { name: 'Session locked' });
/** The clock goes on while no timer runs: the computer slept, or the browser held the page. */
const clockAt = (at: number) => vi.spyOn(Date, 'now').mockReturnValue(at);
const shown = (container: HTMLElement) => container.style.display !== 'none' && container.childElementCount > 0;

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe('the idle lock', () => {
  it('UIO-U-155 the windows of one person count one idle time, lock together and open together', async () => {
    const user = userEvent.setup();
    const shared = sharedStore();
    const first = await open({ platform: { idle: shared.store } });
    const second = await open({ platform: { idle: shared.store } });
    await waitFor(() => {
      expect(shown(first.container) && shown(second.container)).toBe(true);
    });
    const start = Date.now();

    // What is done in one window keeps the other one open.
    clockAt(start + 50_000);
    fireEvent.pointerDown(first.container);
    expect(shared.state().last).toBe(start + 50_000);
    clockAt(start + 90_000);
    act(() => void window.dispatchEvent(new Event('focus')));
    expect(lock()).toBeNull();

    clockAt(start + 50_000 + minute);
    act(() => void window.dispatchEvent(new Event('focus')));
    await waitFor(() => {
      expect(screen.queryAllByRole('dialog', { name: 'Session locked', hidden: true })).toHaveLength(2);
    });
    expect(shared.state().locked).toBe(true);
    const [dialog] = screen.getAllByRole('dialog', { name: 'Session locked', hidden: true }) as [HTMLElement];
    await user.type(within(dialog).getByLabelText('Password'), 'secret');
    fireEvent.submit(dialog.querySelector('form') as HTMLElement);
    await waitFor(() => {
      expect(screen.queryAllByRole('dialog', { name: 'Session locked', hidden: true })).toHaveLength(0);
    });
    expect(shared.state().locked).toBe(false);
  });

  it('UIO-U-156 a page that is loaded again starts locked when it was locked, or when nobody was here for the idle time', async () => {
    const now = Date.now();
    for (const [kept, locked] of [
      [{ last: now - 1_000, locked: true }, true],
      [{ last: now - minute, locked: false }, true],
      [{ last: now + 10 * minute, locked: false }, true], // the clock was set back
      [undefined, true], // nothing is known
      [{ last: now - 1_000, locked: false }, false],
    ] as const) {
      const h = await open({
        signedIn: false,
        restored: true,
        ...(kept === undefined ? {} : { storage: { [idleKey]: JSON.stringify(kept) } }),
      });
      await waitFor(() => {
        expect(h.container.childElementCount).toBeGreaterThan(0);
      });
      expect(lock() !== null, JSON.stringify(kept)).toBe(locked);
      expect(shown(h.container)).toBe(!locked);
      expect((JSON.parse(h.storage.get(idleKey) ?? '') as IdleState).locked).toBe(locked);
      cleanup();
    }
  });

  it('UIO-U-157 nothing is shown before it is known whether the session is locked', async () => {
    let answer: (state: IdleState) => void = () => undefined;
    const shared = sharedStore();
    const h = await open({
      platform: { idle: { ...shared.store, load: () => new Promise((resolve) => (answer = resolve)) } },
    });
    expect(h.container.childElementCount).toBe(0);
    act(() => {
      answer({ last: Date.now(), locked: true });
    });
    expect(await screen.findByRole('dialog', { name: 'Session locked' })).not.toBeNull();
    expect(shown(h.container)).toBe(false);
  });

  it('UIO-U-158 after the sleep the clock decides, and the first touch does nothing but lock', async () => {
    const h = await open();
    await waitFor(() => {
      expect(shown(h.container)).toBe(true);
    });
    const pressed = vi.fn();
    document.addEventListener('pointerdown', pressed);
    clockAt(Date.now() + 8 * 60 * minute);
    // No timer has run yet.
    fireEvent.pointerDown(h.container);
    expect(pressed).not.toHaveBeenCalled();
    expect(lock()).not.toBeNull();
    document.removeEventListener('pointerdown', pressed);
  });

  it('UIO-U-159 the desktop shows an empty screen from the sleep until the clock was looked at', async () => {
    const shared = sharedStore();
    const h = await open({ platform: { idle: shared.store } });
    await waitFor(() => {
      expect(shown(h.container)).toBe(true);
    });
    act(() => {
      shared.power(false);
    });
    expect(shown(h.container)).toBe(false);
    expect(lock()).toBeNull();
    act(() => {
      shared.power(true);
    });
    expect(shown(h.container)).toBe(true);

    act(() => {
      shared.power(false);
    });
    clockAt(Date.now() + 2 * minute);
    act(() => {
      shared.power(true);
    });
    expect(lock()).not.toBeNull();
    expect(shown(h.container)).toBe(false);
  });

  it('UIO-U-160 a new idle time counts from the next refresh on', async () => {
    let seconds = 600;
    const h = await open({
      idleLockMs: 600_000,
      routes: { 'POST /api/v1/auth/refresh': () => ({ ...tokens(), idleLock: { seconds, password: true } }) },
    });
    await waitFor(() => {
      expect(shown(h.container)).toBe(true);
    });
    const start = Date.now();
    clockAt(start + 2 * minute);
    act(() => void window.dispatchEvent(new Event('focus')));
    expect(lock()).toBeNull();
    seconds = 60;
    await act(() => h.auth.refresh());
    act(() => void window.dispatchEvent(new Event('focus')));
    expect(lock()).not.toBeNull();
  });

  it('UIO-U-164 an account that never locks has no lock, also not one from before, and gets one again', async () => {
    let seconds: number | null = null;
    const shared = sharedStore({ last: Date.now() - 90 * 24 * 60 * minute, locked: true });
    const h = await open({
      idleLockMs: null,
      restored: true,
      platform: { idle: shared.store },
      routes: { 'POST /api/v1/auth/refresh': () => ({ ...tokens(), idleLock: { seconds, password: true } }) },
    });
    await waitFor(() => {
      expect(shown(h.container)).toBe(true);
    });
    clockAt(Date.now() + 365 * 24 * 60 * minute);
    act(() => void window.dispatchEvent(new Event('focus')));
    fireEvent.pointerDown(h.container);
    expect(lock()).toBeNull();
    seconds = 60;
    await act(() => h.auth.refresh());
    expect(lock()).not.toBeNull();
    h.unmount();

    // Nothing kept from before: open too.
    const other = await open({ idleLockMs: null, restored: true });
    await waitFor(() => {
      expect(shown(other.container)).toBe(true);
    });
    expect(lock()).toBeNull();
  });

  it('UIO-U-165 a pointer that moves is somebody, one that lies still is not', async () => {
    const shared = sharedStore();
    const h = await open({ platform: { idle: shared.store } });
    await waitFor(() => {
      expect(shown(h.container)).toBe(true);
    });
    const start = Date.now();
    const move = (screenX: number) =>
      fireEvent(h.container, new MouseEvent('pointermove', { bubbles: true, cancelable: true, screenX, screenY: 5 }));
    clockAt(start + 30_000);
    move(10);
    move(10);
    expect(shared.state().last).toBeLessThan(start + 30_000);
    move(11);
    expect(shared.state().last).toBe(start + 30_000);
    // Written once a second at most.
    clockAt(start + 30_500);
    move(12);
    expect(shared.state().last).toBe(start + 30_000);
    clockAt(start + 31_000);
    move(13);
    expect(shared.state().last).toBe(start + 31_000);

    clockAt(start + 31_000 + minute);
    expect(move(14)).toBe(false);
    expect(lock()).not.toBeNull();
    expect(shared.state().last).toBe(start + 31_000);
  });

  it('UIO-U-161 a node that does not answer leaves the screen locked and says why', async () => {
    const user = userEvent.setup();
    let status = 503;
    const h = await open({
      idleLockMs: 150,
      routes: {
        'POST /api/v1/auth/unlock': () =>
          status === 503 ? problem(503, 'common.unavailable') : problem(401, 'identity.signin.locked'),
      },
    });
    const password = await screen.findByLabelText('Password', {}, { timeout: 2_000 });
    await user.type(password, 'secret{Enter}');
    const said = (await screen.findByRole('alert')).textContent;
    expect(said).not.toBe('');
    status = 401;
    await user.type(password, '{Enter}');
    await waitFor(() => {
      expect(screen.getByRole('alert').textContent).not.toBe(said);
    });
    expect(lock()).not.toBeNull();
    expect(shown(h.container)).toBe(false);
  });

  it('UIO-U-162 who has no password here can only sign out, and a new sign-in opens the screen', async () => {
    const user = userEvent.setup();
    const h = await open({
      routes: {
        'POST /api/v1/auth/sign-in': () => ({ ...tokens(), idleLock: { seconds: 60, password: false } }),
      },
      storage: { [idleKey]: JSON.stringify({ last: Date.now(), locked: true }) },
    });
    const dialog = await screen.findByRole('dialog', { name: 'Session locked' });
    expect(dialog.querySelector('input')).toBeNull();
    await user.click(within(dialog).getByRole('button', { name: 'Sign out' }));
    await user.type(await screen.findByLabelText('Login'), 'admin');
    await user.type(screen.getByLabelText('Password'), 'secret{Enter}');
    await waitFor(() => {
      expect(screen.queryByLabelText('Login')).toBeNull();
    });
    expect(lock()).toBeNull();
    expect((JSON.parse(h.storage.get(idleKey) ?? '') as IdleState).locked).toBe(false);
  });

  it('UIO-U-163 the tabs of a browser share it through the storage; an older window cannot lock over a later input', async () => {
    const storage = memoryStorage();
    const one = storageIdleStore(storage);
    const heard: IdleState[] = [];
    const stop = storageIdleStore(storage).subscribe('u', (state) => heard.push(state));
    await one.open('u', 1_000);
    one.input('u', 5_000);
    expect(await one.lock('u', 1_000)).toEqual({ last: 5_000, locked: false });
    expect(await one.lock('u', 5_000)).toEqual({ last: 5_000, locked: true });
    one.input('u', 9_000);
    expect(await one.load('u')).toEqual({ last: 5_000, locked: true });
    window.dispatchEvent(new StorageEvent('storage', { key: 'wp.u.idle', newValue: storage.get('wp.u.idle') }));
    window.dispatchEvent(new StorageEvent('storage', { key: 'wp.other.idle', newValue: '{"last":1,"locked":false}' }));
    expect(heard).toEqual([{ last: 5_000, locked: true }]);
    stop();
    storage.set('wp.u.idle', 'broken');
    expect(await one.load('u')).toBeUndefined();
  });
});
