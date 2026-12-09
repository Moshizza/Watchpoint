import { describe, expect, it } from 'vitest';
import type { WatchpointDesktopBridge } from '@watchpoint/desktop/bridge';
import { createDesktopPlatform, desktopBridge } from './DesktopPlatform.ts';

function fakeBridge() {
  const saved: [string, string | undefined][] = [];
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
  };
  return { bridge, saved };
}

describe('desktop platform adapter', () => {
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
});
