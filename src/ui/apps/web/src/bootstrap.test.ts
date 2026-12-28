import type { SessionInfo } from '@watchpoint/api-client';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cultureOf, reloadForAnotherUser } from './bootstrap.tsx';
import { createLiveStatusFeed } from '@watchpoint/operation';
import { keepLive, restartMs } from '@watchpoint/live';
import { askMs, askWhileDown } from './askWhileDown.ts';

function sessions() {
  const listeners: ((session: SessionInfo | undefined) => void)[] = [];
  return {
    auth: {
      subscribe: (listener: (session: SessionInfo | undefined) => void) => {
        listeners.push(listener);
        return () => undefined;
      },
    },
    set: (sessionId: string | undefined, user = 'u1') => {
      const next: SessionInfo | undefined =
        sessionId === undefined
          ? undefined
          : { sessionId, user: { id: user }, clientKind: 'web', accessExpiresAt: 0, restored: true };
      listeners.forEach((listener) => {
        listener(next);
      });
    },
  };
}

afterEach(() => {
  vi.useRealTimers();
});

describe('the web client', () => {
  it('WEB-U-026 the live stream runs once for a session, and again after the node ended it', async () => {
    vi.useFakeTimers();
    const s = sessions();
    const live = { start: vi.fn(() => Promise.resolve()), stop: vi.fn(() => Promise.resolve()) };
    const stream = keepLive(s.auth, live, () => undefined);

    s.set('a');
    s.set('a');
    await vi.advanceTimersByTimeAsync(0);
    expect(live.start).toHaveBeenCalledTimes(1);

    expect(stream.running()).toBe(true);
    stream.ended();
    expect(stream.running()).toBe(false);
    s.set('a');
    await vi.advanceTimersByTimeAsync(0);
    expect(live.start).toHaveBeenCalledTimes(2);

    s.set('b');
    await vi.advanceTimersByTimeAsync(0);
    expect(live.stop).toHaveBeenCalledTimes(1);
    expect(live.start).toHaveBeenCalledTimes(3);

    s.set(undefined);
    await vi.advanceTimersByTimeAsync(0);
    expect(live.stop).toHaveBeenCalledTimes(2);
  });

  it('WEB-U-026 a first connection that fails is tried again while the session lasts', async () => {
    vi.useFakeTimers();
    const s = sessions();
    const live = { start: vi.fn(() => Promise.reject(new Error('down'))), stop: vi.fn(() => Promise.resolve()) };
    const failed = vi.fn();
    keepLive(s.auth, live, failed);
    s.set('a');
    await vi.advanceTimersByTimeAsync(restartMs);
    expect(live.start).toHaveBeenCalledTimes(2);
    expect(failed).toHaveBeenCalledTimes(2);
    s.set(undefined);
    await vi.advanceTimersByTimeAsync(3 * restartMs);
    expect(live.start).toHaveBeenCalledTimes(2);
  });

  it('WEB-U-026 while the live stream is down the node is asked now and then, and not otherwise', async () => {
    vi.useFakeTimers();
    const feed = createLiveStatusFeed('connecting');
    const ask = vi.fn(() => Promise.reject(new Error('refused')));
    askWhileDown(feed, ask);
    await vi.advanceTimersByTimeAsync(5 * askMs);
    expect(ask).not.toHaveBeenCalled();

    feed.set('reconnecting');
    await vi.advanceTimersByTimeAsync(3 * askMs);
    expect(ask).toHaveBeenCalledTimes(3);
    feed.set('connected');
    await vi.advanceTimersByTimeAsync(5 * askMs);
    expect(ask).toHaveBeenCalledTimes(3);
  });

  it("WEB-U-024 the session of another person from another tab does not go on with the first one's page", () => {
    const s = sessions();
    const reload = vi.fn();
    reloadForAnotherUser(s.auth, reload);
    s.set('a', 'u1');
    s.set('a', 'u1');
    s.set(undefined);
    s.set('b', 'u2');
    expect(reload).not.toHaveBeenCalled();
    s.set('c', 'u3');
    expect(reload).toHaveBeenCalledTimes(1);
  });

  it('WEB-U-026 the language is the chosen one, else the one of the browser', () => {
    expect(cultureOf(null, 'fr-CA')).toBe('fr');
    expect(cultureOf('ar', 'fr-CA')).toBe('ar');
    expect(cultureOf(null, 'de')).toBe('en');
  });
});
