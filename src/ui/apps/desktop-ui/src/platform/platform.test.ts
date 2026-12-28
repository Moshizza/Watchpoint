import { describe, expect, it, vi } from 'vitest';
import { initialRoute } from '../bootstrap.tsx';
import type { WatchpointDesktopBridge } from '@watchpoint/desktop/bridge';
import { createDesktopPlatform, desktopBridge } from './DesktopPlatform.ts';

function fakeBridge() {
  const saved: [string, string | undefined][] = [];
  const calls: string[] = [];
  const leaderListeners = new Set<(leader: boolean) => void>();
  const bridge: WatchpointDesktopBridge = {
    getInfo: () => Promise.reject(new Error('unused')),
    tokens: {
      load: (key) => Promise.resolve(key === 'session' ? 'refresh-1' : undefined),
      save: (key, token) => {
        saved.push([key, token]);
        return Promise.resolve();
      },
    },
    failover: () => Promise.resolve(),
    openExternal: () => Promise.resolve(),
    workstation: {
      status: () => Promise.resolve({ state: 'notEnrolled' }),
      enroll: () => Promise.reject(new Error('unused')),
      signIn: () => Promise.resolve({ status: 0 }),
    },
    windows: {
      open: (route, options) => {
        calls.push(`open ${route} ${JSON.stringify(options)}`);
        return Promise.resolve();
      },
      restore: (user) => {
        calls.push(`restore ${user}`);
        return Promise.resolve();
      },
      bringToFront: () => {
        calls.push('front');
        return Promise.resolve();
      },
      kind: () => 'main',
    },
    notify: (title, body, route) => {
      calls.push(`notify ${title}|${body}|${route ?? '∅'}`);
      return Promise.resolve();
    },
    sound: {
      isLeader: () => Promise.resolve(true),
      onLeaderChange: (listener) => {
        leaderListeners.add(listener);
        return () => leaderListeners.delete(listener);
      },
    },
    onNavigate: () => () => undefined,
  };
  const emitLeader = (leader: boolean) => {
    for (const listener of leaderListeners) {
      listener(leader);
    }
  };
  return { bridge, saved, calls, emitLeader };
}

describe('desktop platform adapter', () => {
  it('DSK-U-042 the idle lock is the one of the shell, for this user; an older shell has none', async () => {
    const { bridge } = fakeBridge();
    const make = (b: WatchpointDesktopBridge) =>
      createDesktopPlatform({
        bridge: b,
        origin: 'https://wp1',
        storage: { getItem: () => null, setItem: () => undefined },
      });
    expect(make(bridge).idle).toBeUndefined();

    const told: ((userKey: string, state: { last: number; locked: boolean }) => void)[] = [];
    const input = vi.fn(() => Promise.reject(new Error('gone')));
    const { idle } = make({
      ...bridge,
      idle: {
        load: (user) => Promise.resolve({ last: user.length, locked: true }),
        input,
        lock: (_user, last) => Promise.resolve({ last, locked: true }),
        open: () => Promise.resolve(),
        onChange: (listener) => {
          told.push(listener);
          return () => undefined;
        },
        onPower: () => () => undefined,
      },
    });
    expect(await idle?.load('abc')).toEqual({ last: 3, locked: true });
    idle?.input('abc', 5);
    expect(input).toHaveBeenCalledWith('abc', 5);
    const heard = vi.fn();
    idle?.subscribe('abc', heard);
    told[0]?.('other', { last: 1, locked: true });
    told[0]?.('abc', { last: 2, locked: true });
    expect(heard.mock.calls).toEqual([[{ last: 2, locked: true }]]);
  });

  it('DSK-U-013 refresh tokens go through the shell vault, never page storage', async () => {
    const { bridge, saved } = fakeBridge();
    const storage = new Map<string, string>();
    const platform = createDesktopPlatform({
      bridge,
      origin: 'https://wp1.site.local:8443',
      storage: { getItem: (k) => storage.get(k) ?? null, setItem: (k, v) => storage.set(k, v) },
    });
    expect(platform.kind).toBe('desktop');
    expect(await platform.tokenStore.loadRefreshToken()).toBe('refresh-1');
    await platform.tokenStore.saveRefreshToken('refresh-2');
    await platform.tokenStore.saveRefreshToken(undefined);
    expect(saved).toEqual([
      ['session', 'refresh-2'],
      ['session', undefined],
    ]);
    platform.storage.set('wp.u.theme', '"dark"');
    expect(platform.storage.get('wp.u.theme')).toBe('"dark"');
    expect([...storage.keys()]).toEqual(['wp.u.theme']);
    expect(platform.serverProfile()).toEqual({ baseUrl: 'https://wp1.site.local:8443' });
    expect(desktopBridge({ watchpointDesktop: bridge })).toBe(bridge);
    expect(desktopBridge({})).toBeUndefined();
  });

  it('DSK-U-021 windows, bring to front, notifications and the sound leader go to the shell', async () => {
    const { bridge, calls, emitLeader } = fakeBridge();
    const platform = createDesktopPlatform({
      bridge,
      origin: 'https://wp1.site.local:8443',
      storage: { getItem: () => null, setItem: () => undefined },
    });
    platform.openInNewWindow?.('/alarms');
    platform.openInNewWindow?.('/alarms', { monitor: 1 });
    platform.bringToFront?.();
    platform.showOsNotification?.('Critical alarm: Door', 'Active', '/alarms/a1');
    expect(calls).toEqual([
      'open /alarms {"kind":"panel"}',
      'open /alarms {"kind":"panel","monitor":1}',
      'front',
      'notify Critical alarm: Door|Active|/alarms/a1',
    ]);
    const leadership = platform.soundLeadership;
    expect(leadership).toBeDefined();
    const changed = vi.fn();
    leadership?.subscribe(changed);
    await vi.waitFor(() => expect(leadership?.isLeader()).toBe(true));
    emitLeader(false);
    expect(leadership?.isLeader()).toBe(false);
    expect(changed).toHaveBeenCalledTimes(2);
    // No audio context in this environment: sounds are silent, never throwing.
    expect(() => platform.playSound('critical', true).stop()).not.toThrow();
  });

  it('DSK-U-021 a secondary window opens on its URL fragment route, safe routes only', () => {
    expect(initialRoute('#/alarms')).toBe('/alarms');
    expect(initialRoute('#/devices/d1?tab=alarms')).toBe('/devices/d1?tab=alarms');
    expect(initialRoute('')).toBe('/explore');
    for (const bad of ['#alarms', '#//evil.example', '#/a b', '#javascript:alert(1)']) {
      expect(initialRoute(bad)).toBe('/explore');
    }
  });
});
