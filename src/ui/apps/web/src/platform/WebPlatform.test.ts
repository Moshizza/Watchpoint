import { createApiWithAuth } from '@watchpoint/api-client';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { clientInstanceId, createWebPlatform, lockWaitMs, whileNoOtherTab, type BrowserWindow } from './WebPlatform.ts';

type Locks = Pick<LockManager, 'request'>;

function store(): Pick<Storage, 'getItem' | 'setItem'> & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return { data, getItem: (key) => data.get(key) ?? null, setItem: (key, value) => void data.set(key, value) };
}

/** One lock for all tabs, given in turn; a request that is aborted while it waits is refused, as the browser does. */
function webLocks(): Locks {
  let last: Promise<unknown> = Promise.resolve();
  const request = (_name: string, options: LockOptions, run: () => Promise<unknown>) => {
    const turn = last;
    const mine = new Promise((resolve, reject) => {
      let aborted = false;
      options.signal?.addEventListener('abort', () => {
        aborted = true;
        reject(new DOMException('aborted', 'AbortError'));
      });
      void turn.then(() => (aborted ? undefined : run().then(resolve, reject)));
    });
    last = mine.catch(() => undefined);
    return mine;
  };
  return { request: request as unknown as LockManager['request'] };
}

function browser(locks?: Locks) {
  const localStorage = store();
  const sessionStorage = store();
  const document = { cookie: '' };
  const assign = vi.fn();
  const window: BrowserWindow = {
    location: { origin: 'https://wp.test', assign },
    document,
    localStorage,
    sessionStorage,
    navigator: { locks },
  };
  return { window, localStorage, sessionStorage, document, assign };
}

/** The node's side of the session cookie: each value works once, and a second use at the same moment is refused. */
function node(document: { cookie: string }) {
  let valid = 1;
  let inUse = 0;
  const seen = { refreshes: 0, atOnce: 0, instances: new Set<unknown>(), bodies: [] as string[] };
  const fetch = async (request: Request) => {
    const cookie = document.cookie;
    const text = await request.text();
    seen.bodies.push(text);
    seen.instances.add((JSON.parse(text) as { clientInstanceId: unknown }).clientInstanceId);
    seen.refreshes += 1;
    inUse += 1;
    seen.atOnce = Math.max(seen.atOnce, inUse);
    await new Promise((resolve) => setTimeout(resolve, 5));
    inUse -= 1;
    const good = cookie === `__Host-wp_csrf=c${valid}` && request.headers.get('X-Watchpoint-Csrf') === `c${valid}`;
    if (!good) {
      return Response.json({ status: 401, code: 'identity.refresh.invalid', args: {} }, { status: 401 });
    }
    valid += 1;
    document.cookie = `__Host-wp_csrf=c${valid}`;
    return Response.json({
      accessToken: `access-${valid}`,
      accessExpiresAt: new Date(Date.now() + 600_000).toISOString(),
      refreshToken: null,
      sessionId: 's1',
      user: { id: 'u1' },
    });
  };
  document.cookie = '__Host-wp_csrf=c1';
  return { fetch, seen };
}

function tab(window: BrowserWindow, fetch: (request: Request) => Promise<Response>) {
  return createApiWithAuth({
    baseUrl: window.location.origin,
    fetch,
    language: () => 'en',
    store: createWebPlatform(window).tokenStore,
    client: {
      kind: 'web',
      get clientInstanceId() {
        return clientInstanceId(window.localStorage);
      },
      appVersion: 'web',
    },
  }).auth;
}

afterEach(() => {
  vi.useRealTimers();
});

describe('the session of a browser', () => {
  it('WEB-U-003 the page stores nothing of the session; a refresh goes with the cookie and its header', async () => {
    const b = browser(webLocks());
    const n = node(b.document);
    const auth = tab(b.window, n.fetch);

    expect(await auth.refresh()).toBe(true);
    expect(await auth.getAccessToken()).toBe('access-2');
    const stored = [...b.localStorage.data, ...b.sessionStorage.data].flat().join(' ');
    expect(stored).not.toContain('access-');
    expect([...b.localStorage.data.keys()]).toEqual(['wp.clientInstanceId']);
    expect(n.seen.bodies[0]).not.toContain('refreshToken');
  });

  it('WEB-U-003 without the readable cookie nothing is asked', async () => {
    const b = browser(webLocks());
    const n = node(b.document);
    b.document.cookie = 'other=1; __Host-wp_csrf=';
    expect(await tab(b.window, n.fetch).refresh()).toBe(false);
    expect(n.seen.refreshes).toBe(0);
  });

  it('WEB-U-024 the tabs of a browser refresh one after the other, as the same client', async () => {
    const b = browser(webLocks());
    const n = node(b.document);
    const tabs = [1, 2, 3, 4].map(() => tab(b.window, n.fetch));

    expect(await Promise.all(tabs.map((t) => t.refresh()))).toEqual([true, true, true, true]);
    expect(n.seen.atOnce).toBe(1);
    expect(n.seen.instances.size).toBe(1);
  });

  it('WEB-U-024 without the Web Locks API a refresh works all the same', async () => {
    const b = browser();
    const n = node(b.document);
    expect(await tab(b.window, n.fetch).refresh()).toBe(true);
  });

  it('WEB-U-024 a tab that never gives the lock back is not waited for', async () => {
    vi.useFakeTimers();
    const locks = webLocks();
    void whileNoOtherTab(locks, () => new Promise<never>(() => undefined));
    const run = vi.fn(() => Promise.resolve('done'));
    const waiting = whileNoOtherTab(locks, run);

    await vi.advanceTimersByTimeAsync(lockWaitMs - 1);
    expect(run).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    expect(await waiting).toBe('done');
    expect(run).toHaveBeenCalledTimes(1);
  });

  it('WEB-U-024 a refresh that fails under the lock is not repeated, and one that takes long is not cut', async () => {
    vi.useFakeTimers();
    const failing = vi.fn(() => Promise.reject(new Error('refused')));
    await expect(whileNoOtherTab(webLocks(), failing)).rejects.toThrow('refused');
    expect(failing).toHaveBeenCalledTimes(1);

    const slow = vi.fn(() => new Promise<string>((resolve) => setTimeout(() => resolve('slow'), 3 * lockWaitMs)));
    const answer = whileNoOtherTab(webLocks(), slow);
    await vi.advanceTimersByTimeAsync(3 * lockWaitMs);
    expect(await answer).toBe('slow');
    expect(slow).toHaveBeenCalledTimes(1);
  });
});

describe('sign-in with a provider', () => {
  it('WEB-U-025 leaves for the provider as this browser and remembers where to go on', () => {
    const b = browser();
    const external = createWebPlatform(b.window).externalSignIn;
    external?.start('0197a0c2', '/alarms/1');

    const url = new URL(String(b.assign.mock.calls[0]?.[0]), 'https://wp.test');
    expect(url.pathname).toBe('/api/v1/auth/oidc/0197a0c2/start');
    expect(Object.fromEntries(url.searchParams)).toEqual({
      clientKind: 'web',
      clientInstanceId: clientInstanceId(b.localStorage),
      redirect: '/app/web/auth/callback',
    });
    expect(external?.from()).toBe('/alarms/1');
    external?.start('0197a0c2', undefined);
    expect(external?.from()).toBeUndefined();
  });

  it('WEB-U-003 a refusal of the whole client is told, also when it was a refresh', async () => {
    const b = browser();
    b.document.cookie = '__Host-wp_csrf=c1';
    const reasons: string[] = [];
    const { auth } = createApiWithAuth({
      baseUrl: 'https://wp.test',
      fetch: () =>
        Promise.resolve(
          Response.json({ status: 403, code: 'identity.web.network_not_allowed', args: {} }, { status: 403 }),
        ),
      language: () => 'en',
      store: createWebPlatform(b.window).tokenStore,
      client: { kind: 'web', clientInstanceId: 'x', appVersion: 'web' },
      onForbidden: (error) => reasons.push(error.code),
    });
    expect(await auth.refresh()).toBe(false);
    expect(reasons).toEqual(['identity.web.network_not_allowed']);
  });
});
