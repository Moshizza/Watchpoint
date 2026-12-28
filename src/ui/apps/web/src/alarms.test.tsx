import { act, cleanup, fireEvent, screen, waitFor } from '@testing-library/react';
import { renderOperation } from '@watchpoint/operation/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { webExtensions } from './extensions.ts';
import { hiddenMs, pauseWhileHidden, pausedTopics } from './pauseWhileHidden.ts';
import { createNotifications } from './platform/notifications.ts';

type Answer = 'default' | 'granted' | 'denied';

/** The notifications of a browser; `answer` is what the person says to its question. */
function browserWith(answer: Answer, before: Answer = 'default') {
  const shown: FakeNotification[] = [];
  class FakeNotification {
    static permission: Answer = before;
    static requestPermission = vi.fn(() => {
      FakeNotification.permission = answer;
      return Promise.resolve(answer);
    });
    onclick: (() => void) | null = null;
    onclose: (() => void) | null = null;
    readonly close = vi.fn(() => this.onclose?.());
    constructor(
      readonly title: string,
      readonly options: NotificationOptions,
    ) {
      shown.push(this);
    }
  }
  let leave: () => void = () => undefined;
  const window = {
    Notification: FakeNotification as unknown as typeof Notification,
    focus: vi.fn(),
    addEventListener: (_type: 'pagehide', listener: () => void) => {
      leave = listener;
    },
  };
  return { window, shown, asked: FakeNotification.requestPermission, leave: () => leave() };
}

const alarm = (id: string, band: string, state = 'active') => ({
  id,
  device: null,
  state,
  priority: band === 'critical' ? 3 : 150,
  band,
  titleKey: 'alarms.title',
  titleArgs: { name: 'Door forced' },
  raisedAt: '2026-12-09T10:00:00.000Z',
  lastOccurrenceAt: '2026-12-09T10:00:00.000Z',
  count: 1,
  escalationLevel: 0,
  removed: false,
});

const see = (state: 'visible' | 'hidden') => {
  Object.defineProperty(document, 'visibilityState', { value: state, configurable: true });
  act(() => {
    document.dispatchEvent(new Event('visibilitychange'));
  });
};

async function start(browser: ReturnType<typeof browserWith>, storage: Record<string, string> = {}) {
  const notifications = createNotifications(browser.window);
  const playing = new Set<string>();
  const list = () => ({ items: [], nextCursor: null });
  const h = await renderOperation({
    signedIn: true,
    extensions: webExtensions,
    storage,
    navigation: notifications.navigation,
    platform: {
      kind: 'web',
      ...notifications.platform,
      playSound: (sound) => {
        playing.add(sound);
        return { stop: () => playing.delete(sound) };
      },
    },
    routes: {
      'GET /api/v1/locations': list,
      'GET /api/v1/servers': list,
      'GET /api/v1/devices': list,
      'GET /api/v1/me/permissions': () => ({ permissions: [] }),
      'GET /api/v1/alarms/{id}': ({ params }) => ({ alarm: alarm(params['id'] ?? '', 'critical'), timeline: [] }),
    },
  });
  await waitFor(() => {
    expect(h.live.subscriptions.get('alarms')).toBeDefined();
  });
  act(() => h.live.emitSnapshot('alarms', [], 1));
  let sequence = 1;
  const raise = (id: string, band = 'critical', state = 'active') =>
    act(() => h.live.emitDelta('alarms', alarm(id, band, state), ++sequence));
  return { h, raise, playing, notifications };
}

const wanted = { 'wp.user-1.alarms.browserNotifications': 'true' };
const plain = (text: string | undefined) => text?.replace(/[\u2066-\u2069]/g, '');

afterEach(() => {
  cleanup();
  Reflect.deleteProperty(document, 'visibilityState');
  document.title = '';
  vi.restoreAllMocks();
  vi.useRealTimers();
});

describe('alarms in a browser', () => {
  it('WEB-U-006 the browser asks only after the click, and a click on a notification opens the alarm', async () => {
    const browser = browserWith('granted');
    const { h, raise } = await start(browser);
    see('hidden');
    raise('a1');
    await waitFor(() => {
      expect(plain(document.title)).toBe('Critical alarm: Door forced');
    });
    expect(browser.asked).not.toHaveBeenCalled();
    expect(browser.shown).toEqual([]);

    see('visible');
    const button = screen.getByTestId('alarm-notify');
    expect(button.getAttribute('aria-pressed')).toBe('false');
    fireEvent.click(button);
    await waitFor(() => {
      expect(button.getAttribute('aria-pressed')).toBe('true');
    });
    expect(browser.asked).toHaveBeenCalledTimes(1);
    expect(h.storage.get('wp.user-1.alarms.browserNotifications')).toBe('true');

    // While somebody looks at the tab the alarm itself opens.
    raise('a2');
    await act(() => new Promise((resolve) => setTimeout(resolve, 60)));
    expect(browser.shown).toEqual([]);
    expect(document.title).toBe('');
    see('hidden');
    raise('a3');
    await waitFor(() => {
      expect(browser.shown).toHaveLength(1);
    });
    expect(browser.shown[0]?.options.tag).toBe('/alarms/a3');
    act(() => browser.shown[0]?.onclick?.());
    expect(browser.window.focus).toHaveBeenCalledTimes(1);
    expect(browser.shown[0]?.close).toHaveBeenCalledTimes(1);
    await screen.findByTestId('alarm-page');

    // Not wanted any more: the browser is not asked again and nothing is shown.
    fireEvent.click(button);
    expect(button.getAttribute('aria-pressed')).toBe('false');
    raise('a4');
    await waitFor(() => {
      expect(plain(document.title)).toBe('Critical alarm: Door forced');
    });
    expect(browser.shown).toHaveLength(1);
  });

  it('WEB-U-006 says so when the browser blocks them, and does not ask again', async () => {
    const browser = browserWith('denied');
    await start(browser);
    fireEvent.click(screen.getByTestId('alarm-notify'));
    await screen.findByText(/^The browser blocks notifications from this site/);
    fireEvent.click(screen.getByTestId('alarm-notify'));
    await waitFor(() => {
      expect(screen.getAllByText(/^The browser blocks/)).toHaveLength(2);
    });
    expect(browser.asked).toHaveBeenCalledTimes(1);
    expect(screen.getByTestId('alarm-notify').getAttribute('aria-pressed')).toBe('false');
  });

  it('WEB-U-006 a browser without notifications has no button; one that refuses them breaks nothing', () => {
    const none = createNotifications({ focus: vi.fn(), addEventListener: vi.fn() });
    expect(none.platform.notifications.permission()).toBe('unsupported');
    none.platform.showOsNotification('a', 'b');

    const refusing = createNotifications({
      Notification: Object.assign(
        function () {
          throw new TypeError('Illegal constructor');
        },
        { permission: 'granted' },
      ) as unknown as typeof Notification,
      focus: vi.fn(),
      addEventListener: vi.fn(),
    });
    refusing.platform.showOsNotification('a', 'b', '/alarms/1');
    expect(refusing.platform.notifications.permission()).toBe('unsupported');
  });

  it('WEB-U-006 nothing stays on the screen after the sign-out or the page', () => {
    const browser = browserWith('granted', 'granted');
    const notifications = createNotifications(browser.window);
    notifications.platform.showOsNotification('a', 'b', '/alarms/1');
    notifications.closeAll();
    notifications.platform.showOsNotification('a', 'b', '/alarms/2');
    browser.leave();
    expect(browser.shown.map((n) => n.close.mock.calls.length)).toEqual([1, 1]);
  });

  it('WEB-U-007 the banner stays until the first click in the page, and the critical sound starts with it', async () => {
    const { raise, playing } = await start(browserWith('default'));
    raise('a1');
    await screen.findByTestId('details-title');
    expect(screen.getByTestId('alarm-sound-enable').textContent).toBe('Click to enable alarm sounds');
    expect(playing.size).toBe(0);
    fireEvent.pointerDown(document.body);
    await waitFor(() => {
      expect(playing).toEqual(new Set(['critical']));
    });
    expect(screen.queryByTestId('alarm-sound-enable')).toBeNull();
  });

  it('WEB-U-008 a critical alarm in a hidden tab: notification, title and sound, though the tab draws no frames', async () => {
    const browser = browserWith('granted', 'granted');
    const { raise, playing } = await start(browser, wanted);
    document.title = 'Watchpoint';
    fireEvent.pointerDown(document.body);
    see('hidden');
    vi.spyOn(globalThis, 'requestAnimationFrame').mockReturnValue(1);
    raise('a1');
    await waitFor(() => {
      expect(browser.shown).toHaveLength(1);
    });
    expect(plain(browser.shown[0]?.title)).toBe('Critical alarm: Door forced');
    expect(playing).toEqual(new Set(['critical']));
    expect(plain(document.title)).toBe('Critical alarm: Door forced');
    await waitFor(
      () => {
        expect(document.title).toBe('Watchpoint');
      },
      { timeout: 2000 },
    );

    // One below the person's threshold only sounds.
    raise('a2', 'medium');
    await waitFor(() => {
      expect(playing).toContain('medium');
    });
    expect(browser.shown).toHaveLength(1);

    see('visible');
    expect(document.title).toBe('Watchpoint');
    await new Promise((resolve) => setTimeout(resolve, 1200));
    expect(document.title).toBe('Watchpoint');
    expect(playing).toContain('critical');
  });

  it('WEB-U-009 a tab hidden for a minute gets only alarms, and everything again when it is seen', async () => {
    vi.useFakeTimers();
    const live = { pause: vi.fn(), resume: vi.fn() };
    pauseWhileHidden(document, live);
    see('hidden');
    await vi.advanceTimersByTimeAsync(hiddenMs - 1);
    see('visible');
    await vi.advanceTimersByTimeAsync(hiddenMs);
    expect(live.pause).not.toHaveBeenCalled();

    see('hidden');
    await vi.advanceTimersByTimeAsync(hiddenMs);
    expect(live.pause).toHaveBeenCalledExactlyOnceWith(pausedTopics);
    expect(pausedTopics).not.toContain('alarms');
    live.resume.mockClear();
    see('visible');
    expect(live.resume).toHaveBeenCalledTimes(1);
  });

  it('WEB-U-027 a tab beyond the live connections of the session says why it has no live data', async () => {
    const { h } = await start(browserWith('default'));
    act(() => {
      h.liveStatus.set('disconnected');
    });
    expect(screen.getByTestId('connection-banner').textContent).toContain('Disconnected');
    act(() => {
      h.liveStatus.tooMany();
    });
    expect(screen.getByTestId('connection-banner').textContent).toContain('Close another one');
    act(() => {
      h.liveStatus.set('connected');
      h.liveStatus.set('disconnected');
    });
    expect(screen.getByTestId('connection-banner').textContent).toContain('Disconnected');
  });
});
