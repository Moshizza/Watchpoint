import { createAuthProvider } from '@watchpoint/api-client';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createLiveClient } from './client.ts';
import type { ConnectionRequest, HubConnectionLike } from './connection.ts';
import { FakeHub } from './testing.ts';

/** A hub that is open from the end of `start` to `stop`, and asks for the token when it connects, as SignalR does. */
class CountedHub extends FakeHub {
  open = false;
  closed = false;
  connecting: Promise<void> | undefined;
  constructor(private readonly token: () => Promise<string>) {
    super();
  }

  override async start(): Promise<void> {
    await super.start();
    await this.token();
    await this.connecting;
    this.open = true;
    this.closed = false;
  }

  override async stop(): Promise<void> {
    await super.stop();
    this.open = false;
    if (!this.closed) {
      this.closed = true;
      this.close();
    }
  }
}

beforeEach(() => {
  vi.useFakeTimers();
});

afterEach(() => {
  vi.useRealTimers();
});

/** The real live client on the real authentication provider, started and stopped as the desktop does it (DSK §3). */
function desktop() {
  let tokens = 0;
  let session = 's1';
  const body = () => ({
    accessToken: `token-${++tokens}`,
    accessExpiresAt: new Date(Date.now() + 600_000).toISOString(),
    refreshToken: 'r',
    sessionId: session,
    user: null,
  });
  const auth = createAuthProvider(
    { request: () => Promise.resolve(body()) } as never,
    { loadRefreshToken: () => Promise.resolve('r'), saveRefreshToken: () => Promise.resolve() },
    { kind: 'desktop', clientInstanceId: 'pc', appVersion: '1' },
  );
  const hubs: CountedHub[] = [];
  const hooks: { made?: (hub: CountedHub) => void } = {};
  const live = createLiveClient({
    url: 'https://wp.test/hub/v1?v=1',
    auth,
    createConnection: (request: ConnectionRequest): HubConnectionLike => {
      const hub = new CountedHub(request.accessToken);
      hooks.made?.(hub);
      hubs.push(hub);
      return hub;
    },
  });
  auth.subscribe((next) => void (next === undefined ? live.stop() : live.start()).catch(() => undefined));
  const settle = () => vi.advanceTimersByTimeAsync(0);
  return {
    auth,
    hubs,
    hooks,
    live,
    settle,
    open: () => hubs.filter((hub) => hub.open).length,
    refresh: async () => {
      await auth.refresh();
      await settle();
    },
    nextSession: () => {
      session = 's2';
    },
  };
}

describe('UIC-U-077 one live connection for a session', () => {
  it('UIC-U-077 refreshes give the new token to the connection there is', async () => {
    const { hubs, live, refresh, open } = desktop();
    await refresh();
    live.subscribe('alarms', {}, { onSnapshot: vi.fn(), onDelta: vi.fn(), onResync: vi.fn() });
    for (let i = 0; i < 5; i++) {
      await refresh();
    }

    expect(hubs).toHaveLength(1);
    expect(open()).toBe(1);
    expect(hubs[0]?.calls('RenewToken')).toEqual([['token-2'], ['token-3'], ['token-4'], ['token-5'], ['token-6']]);
    expect(hubs[0]?.calls('Subscribe')).toHaveLength(1);
  });

  it('UIC-U-077 the renewal of the client itself gives each token once', async () => {
    const { hubs, refresh } = desktop();
    await refresh();

    await vi.advanceTimersByTimeAsync(3 * 480_000 + 1000);

    expect(hubs).toHaveLength(1);
    expect(hubs[0]?.calls('RenewToken')).toEqual([['token-2'], ['token-3'], ['token-4']]);
  });

  it('UIC-U-077 a token renewed while the connection is being made is given to it afterwards', async () => {
    const { hubs, hooks, refresh, settle } = desktop();
    let connected: () => void = () => undefined;
    hooks.made = (hub) => {
      hub.connecting = new Promise((resolve) => (connected = resolve));
    };
    await refresh();
    await refresh();
    connected();
    await settle();

    expect(hubs).toHaveLength(1);
    expect(hubs[0]?.calls('RenewToken')).toEqual([['token-2']]);
  });

  it('UIC-U-077 a token that expired on the server: the same connection comes back', async () => {
    const { hubs, refresh, open } = desktop();
    await refresh();
    hubs[0]?.push('Closing', { Reason: 'tokenExpired' });
    await hubs[0]?.stop();
    await vi.advanceTimersByTimeAsync(1000);

    expect(hubs).toHaveLength(1);
    expect(open()).toBe(1);
    expect(hubs[0]?.starts).toBe(2);
  });

  it('UIC-U-077 another session closes the connection of the one before, for good', async () => {
    const { hubs, live, refresh, open, nextSession } = desktop();
    await refresh();
    nextSession();
    await refresh();
    await vi.advanceTimersByTimeAsync(120_000);

    expect(hubs.map((hub) => hub.open)).toEqual([false, true]);
    expect(live.status).toBe('connected');
    await live.stop();
    expect(open()).toBe(0);
  });

  it('UIC-U-077 a session that ends while its connection is being made leaves none open', async () => {
    const { auth, hubs, hooks, live, refresh, open, settle } = desktop();
    let connected: () => void = () => undefined;
    hooks.made = (hub) => {
      hub.connecting = new Promise((resolve) => (connected = resolve));
    };
    await refresh();
    await auth.signOut();
    connected();
    await settle();

    expect(hubs).toHaveLength(1);
    expect(open()).toBe(0);
    expect(live.status).toBe('disconnected');
  });

  it('UIC-U-077 a first connection that failed is made again by the next refresh', async () => {
    const { hubs, hooks, live, refresh, open } = desktop();
    hooks.made = (hub) => {
      hub.connecting = hubs.length === 0 ? Promise.reject(new Error('no answer')) : undefined;
    };
    await refresh();
    expect(open()).toBe(0);
    await refresh();

    expect(open()).toBe(1);
    expect(live.status).toBe('connected');
  });
});
