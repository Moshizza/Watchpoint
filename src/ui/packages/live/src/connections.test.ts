import { ApiError, NetworkError, createAuthProvider } from '@watchpoint/api-client';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createLiveClient } from './client.ts';
import type { ConnectionRequest, HubConnectionLike } from './connection.ts';
import { createSessionLive, restartMs } from './keepLive.ts';
import { FakeHub, stubAuth } from './testing.ts';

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

/**
 * The real live client on the real authentication provider: started on every change of the session, or `kept` by it as the
 * desktop and the web client do it.
 */
function desktop(kept = false, kind: 'desktop' | 'web' = 'desktop') {
  let tokens = 0;
  let session = 's1';
  const asked: number[] = [];
  const node: { answer?: (() => Promise<never>) | undefined } = {};
  const saveRefreshToken = vi.fn(() => Promise.resolve());
  const body = () => ({
    accessToken: `token-${++tokens}`,
    accessExpiresAt: new Date(Date.now() + 600_000).toISOString(),
    refreshToken: 'r',
    sessionId: session,
    user: null,
  });
  const auth = createAuthProvider(
    {
      request: () => {
        asked.push(Date.now());
        return node.answer === undefined ? Promise.resolve(body()) : node.answer();
      },
    } as never,
    { loadRefreshToken: () => Promise.resolve('r'), saveRefreshToken, csrfToken: () => 'csrf' },
    { kind, clientInstanceId: 'pc', appVersion: '1' },
  );
  const hubs: CountedHub[] = [];
  const hooks: { made?: (hub: CountedHub) => void } = {};
  const statuses: string[] = [];
  const options = {
    onStatus: (status: string) => statuses.push(status),
    url: 'https://wp.test/hub/v1?v=1',
    auth,
    createConnection: (request: ConnectionRequest): HubConnectionLike => {
      const hub = new CountedHub(request.accessToken);
      hooks.made?.(hub);
      hubs.push(hub);
      return hub;
    },
  };
  const live = kept ? createSessionLive(options).live : createLiveClient(options);
  if (!kept) {
    auth.subscribe((next) => void (next === undefined ? live.stop() : live.start()).catch(() => undefined));
  }
  const settle = () => vi.advanceTimersByTimeAsync(0);
  return {
    asked,
    auth,
    node,
    saveRefreshToken,
    hubs,
    hooks,
    live,
    statuses,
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

describe('UIC-U-078 the live stream of an app', () => {
  it('UIC-U-078 a first connection that failed is tried again after 5 s, and until then the page says so', async () => {
    const { hubs, hooks, live, open, refresh, statuses } = desktop(true);
    hooks.made = (hub) => {
      hub.connecting = hubs.length < 2 ? Promise.reject(new Error('no answer')) : undefined;
    };
    await refresh();
    expect(open()).toBe(0);
    await vi.advanceTimersByTimeAsync(restartMs);
    expect(hubs).toHaveLength(2);
    expect(statuses).toEqual(['connecting', 'disconnected', 'disconnected']);

    await vi.advanceTimersByTimeAsync(restartMs);
    expect(restartMs).toBe(5000);
    expect(open()).toBe(1);
    expect(live.status).toBe('connected');
    expect(statuses.at(-1)).toBe('connected');
  });

  it('UIC-U-078 refreshes make no second connection, and none is made after the session', async () => {
    const { auth, hubs, open, refresh, settle } = desktop(true);
    for (let i = 0; i < 4; i++) {
      await refresh();
    }
    await vi.advanceTimersByTimeAsync(480_000);
    expect(hubs).toHaveLength(1);
    expect(hubs[0]?.calls('RenewToken')).toHaveLength(1);

    await auth.signOut();
    await settle();
    await vi.advanceTimersByTimeAsync(60_000);
    expect(hubs).toHaveLength(1);
    expect(open()).toBe(0);
  });
});

describe('UIC-U-079 the node does not answer a refresh', () => {
  const ways = {
    'no answer': () => Promise.reject(new NetworkError('away')),
    'a server fault': () => Promise.reject(new ApiError({ status: 503, code: 'common.unavailable' })),
  };
  describe.each(['desktop', 'web'] as const)('%s', (kind) => {
    it.each(Object.entries(ways))('UIC-U-079 %s for a minute: the session goes on', async (_name, answer) => {
      const { asked, auth, hubs, live, node, refresh, saveRefreshToken } = desktop(true, kind);
      await refresh();
      saveRefreshToken.mockClear();
      node.answer = answer;
      const before = asked.length;
      await vi.advanceTimersByTimeAsync(480_000 + 60_000);

      expect(auth.session?.sessionId).toBe('s1');
      expect(live.status).toBe('connected');
      expect(saveRefreshToken).not.toHaveBeenCalled();
      // Asked again with a growing pause.
      const pauses = asked.slice(before).map((at, i, all) => at - (all[i - 1] ?? at));
      expect(pauses).toEqual([0, 2_000, 5_000, 10_000, 30_000]);

      node.answer = undefined;
      await vi.advanceTimersByTimeAsync(30_000);
      expect(hubs).toHaveLength(1);
      expect(hubs[0]?.calls('RenewToken')).toEqual([['token-2']]);
      expect(auth.session?.sessionId).toBe('s1');
    });
  });

  it('UIC-U-079 away past the end of the access token, live connection too: both come back', async () => {
    const { asked, auth, hubs, live, node, refresh } = desktop(true);
    await refresh();
    const [hub] = hubs as [CountedHub];
    node.answer = ways['no answer'];
    hub.connecting = Promise.reject(new Error('away'));
    hub.connecting.catch(() => undefined);
    hub.close();
    await vi.advanceTimersByTimeAsync(900_000);
    expect(live.status).toBe('reconnecting');
    expect(auth.session?.sessionId).toBe('s1');
    expect(asked.length).toBeLessThan(20);

    node.answer = undefined;
    hub.connecting = undefined;
    await vi.advanceTimersByTimeAsync(31_000);
    expect(live.status).toBe('connected');
    expect(await auth.getAccessToken()).toBe('token-2');
  });
});

describe('UIC-U-081 paused topics', () => {
  const handlers = () => ({ onSnapshot: vi.fn(), onDelta: vi.fn(), onResync: vi.fn(), onError: vi.fn() });
  const topics = (hub: CountedHub | undefined) =>
    (hub?.calls('Subscribe') ?? []).map(([request]) => (request as { Topic: string }).Topic);

  it('UIC-U-081 nothing of them arrives until they go on with a fresh snapshot; the others are left alone', async () => {
    const { hubs, live, refresh, settle } = desktop();
    await refresh();
    const [alarms, devices] = [handlers(), handlers()];
    live.subscribe('alarms', {}, alarms);
    live.subscribe('devices', { ids: ['d'] }, devices);
    await settle();
    const hub = hubs[0];
    hub?.snapshot('s2', 5, [['old']]);
    hub?.delta('s2', 6, [['old']]);

    live.pause(['devices', 'events']);
    live.pause(['devices', 'events']);
    expect(hub?.calls('Unsubscribe')).toEqual([['s2']]);
    expect(devices.onResync.mock.calls).toEqual([['paused']]);
    expect(alarms.onResync).not.toHaveBeenCalled();
    hub?.delta('s2', 7, [['late']]);
    hub?.snapshot('s2', 8, [['late']]);
    hub?.delta('s1', 9, [['alarm']]);
    expect(devices.onDelta).toHaveBeenCalledTimes(1);
    expect(devices.onSnapshot).toHaveBeenCalledTimes(1);
    expect(alarms.onDelta).toHaveBeenCalledTimes(1);

    // Opened, changed or closed in the meantime, and after a reconnect: still nothing is asked.
    const events = handlers();
    const opened = live.subscribe('events', { a: 1 }, events);
    const closed = live.subscribe('events', {}, handlers());
    await opened.update({ a: 2 });
    await closed.close();
    hub?.dropAndReconnect();
    await settle();
    expect(topics(hub)).toEqual(['alarms', 'devices', 'alarms']);

    live.resume();
    await settle();
    expect(hub?.calls('Subscribe').slice(3)).toMatchObject([
      [{ ClientSubscriptionId: 's2', Topic: 'devices', ResumeFrom: null }],
      [{ ClientSubscriptionId: 's3', Topic: 'events', ResumeFrom: null, Filter: '{"a":2}' }],
    ]);
    hub?.snapshot('s2', 20, [['new']]);
    expect(devices.onSnapshot).toHaveBeenLastCalledWith([['new']], 20, true);
    expect([devices, events, alarms].some((h) => h.onError.mock.calls.length > 0)).toBe(false);
  });

  it('UIC-U-081 a subscription whose answer comes after the pause is not taken for open', async () => {
    const { hubs, live, refresh, settle } = desktop();
    await refresh();
    const hub = hubs[0];
    let answer: (value: unknown) => void = () => undefined;
    hub?.answers.set('Subscribe', () => new Promise((resolve) => (answer = resolve)));
    const devices = handlers();
    const subscription = live.subscribe('devices', {}, devices);
    live.pause(['devices']);
    expect(hub?.calls('Unsubscribe')).toHaveLength(1);
    answer({ SubscriptionId: 's1', Resumed: false, Sequence: 1, Error: null });
    await settle();
    await subscription.close();
    expect(hub?.calls('Unsubscribe')).toHaveLength(1);
  });
});

describe('UIC-U-082 the session has the most live connections it may have', () => {
  it('UIC-U-082 is told apart from a node that is away, and the client goes on trying', async () => {
    const auth = stubAuth();
    const listeners: ((session: unknown) => void)[] = [];
    auth.subscribe = (listener) => {
      listeners.push(listener as (session: unknown) => void);
      return () => undefined;
    };
    const refusals = [
      new Error('Failed to fetch'),
      new Error("Failed to complete negotiation with the server: Error: : Status code '409'"),
    ];
    const told: string[] = [];
    const { live } = createSessionLive({
      url: 'https://wp.test/hub/v1?v=1',
      auth,
      onStatus: (status) => told.push(status),
      onTooMany: () => told.push('too many'),
      createConnection: () => {
        const hub = new FakeHub();
        const refusal = refusals.shift();
        hub.start = () => (refusal === undefined ? Promise.resolve() : Promise.reject(refusal));
        return hub;
      },
    });
    listeners.forEach((listener) => {
      listener(auth.session);
    });
    await vi.advanceTimersByTimeAsync(0);
    expect(told).toEqual(['connecting', 'disconnected']);
    await vi.advanceTimersByTimeAsync(restartMs);
    expect(told.at(-1)).toBe('too many');
    await vi.advanceTimersByTimeAsync(restartMs);
    expect(live.status).toBe('connected');
  });
});
