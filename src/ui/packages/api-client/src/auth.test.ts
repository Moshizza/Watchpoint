import { afterEach, describe, expect, it, vi } from 'vitest';
import { createAuthProvider, refreshLimitMs, type ClientDescriptor, type PlatformTokenStore } from './auth.ts';
import { ApiError, NetworkError } from './errors.ts';

const tokens = (n: number) => ({
  accessToken: `access-${n}`,
  accessExpiresAt: new Date(2_000_000 + 600_000).toISOString(),
  refreshToken: `refresh-${n}`,
  refreshExpiresAt: new Date(9_000_000).toISOString(),
  sessionId: 'session-1',
  user: { id: 'user-1', login: 'admin' },
});

function setup(kind: ClientDescriptor['kind'], answers: Record<string, unknown>, stored?: string) {
  const calls: { method: string; path: string; body: unknown }[] = [];
  const api = {
    request: vi.fn((method: string, path: string, init?: { body?: unknown; signal?: AbortSignal }) => {
      calls.push({ method, path, body: init?.body });
      const answer = answers[path];
      return answer instanceof Error ? Promise.reject(answer) : Promise.resolve(answer);
    }),
  };
  const store: PlatformTokenStore = {
    loadRefreshToken: vi.fn(() => Promise.resolve(stored)),
    saveRefreshToken: vi.fn(() => Promise.resolve()),
  };
  const auth = createAuthProvider(
    api,
    store,
    { kind, clientInstanceId: 'inst-1', appVersion: '1.0.0' },
    { now: () => 2_000_000 },
  );
  return { auth, api, store, calls };
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('auth provider', () => {
  it('UIC-U-024 the access token is kept in memory only (no localStorage/sessionStorage writes)', async () => {
    const setItem = vi.fn();
    vi.stubGlobal('localStorage', { setItem });
    vi.stubGlobal('sessionStorage', { setItem });
    const { auth } = setup('web', { '/api/v1/auth/sign-in': tokens(1) });

    const result = await auth.signIn('admin', 'secret');

    expect(result.status).toBe('signed');
    expect(await auth.getAccessToken()).toBe('access-1');
    expect(setItem).not.toHaveBeenCalled();
    expect(JSON.stringify(auth.session)).not.toContain('access-1');
  });

  it('UIC-U-025 the refresh token is persisted through the PlatformTokenStore on desktop and not on the web', async () => {
    const desktop = setup('desktop', { '/api/v1/auth/sign-in': tokens(1) });
    await desktop.auth.signIn('admin', 'secret');
    expect(desktop.store.saveRefreshToken).toHaveBeenCalledWith('refresh-1');

    const web = setup('web', { '/api/v1/auth/sign-in': tokens(1) });
    await web.auth.signIn('admin', 'secret');
    expect(web.store.saveRefreshToken).not.toHaveBeenCalled();

    const restored = setup('desktop', { '/api/v1/auth/refresh': tokens(2) }, 'refresh-stored');
    expect(await restored.auth.getAccessToken()).toBe('access-2');
    expect(restored.calls[0]).toMatchObject({
      path: '/api/v1/auth/refresh',
      body: { refreshToken: 'refresh-stored', clientKind: 'desktop' },
    });
  });

  it('UIC-U-084 the idle time comes with every token, a restored session is told from a new one, and the unlock leaves the session as it is', async () => {
    const answers: Record<string, unknown> = {
      '/api/v1/auth/refresh': { ...tokens(2), idleLock: { seconds: 900, password: true } },
      '/api/v1/auth/sign-in': tokens(3),
      '/api/v1/auth/unlock': { unlocked: false, next: 'totp' },
    };
    const { auth, calls } = setup('desktop', answers, 'refresh-stored');
    await auth.refresh();
    expect(auth.session).toMatchObject({ restored: true, idleLock: { seconds: 900, password: true } });
    answers['/api/v1/auth/refresh'] = { ...tokens(2), idleLock: { seconds: 60, password: true } };
    await auth.refresh();
    expect(auth.session).toMatchObject({ restored: true, idleLock: { seconds: 60 } });

    const before = auth.session;
    expect(await auth.unlock('secret')).toBe('totp');
    answers['/api/v1/auth/unlock'] = { unlocked: true, next: null };
    expect(await auth.unlock('secret', '123456')).toBe('unlocked');
    expect(calls.at(-1)?.body).toEqual({ password: 'secret', totp: '123456' });
    expect(auth.session).toBe(before);

    await auth.signIn('admin', 'secret');
    expect(auth.session?.restored).toBe(false);
    await auth.refresh();
    expect(auth.session?.restored).toBe(false);
  });

  it('UIC-U-076 the web client refreshes with its cookie: no token in the body, the value of the readable cookie in a header', async () => {
    vi.useFakeTimers();
    try {
      const answers: Record<string, unknown> = { '/api/v1/auth/refresh': { ...tokens(2), refreshToken: null } };
      const web = setup('web', answers);
      // No readable cookie: there is no session to go on with, and nothing is asked.
      expect(await web.auth.refresh()).toBe(false);
      web.store.csrfToken = () => undefined;
      expect(await web.auth.refresh()).toBe(false);
      expect(web.calls).toEqual([]);

      web.store.csrfToken = () => 'csrf-1';
      expect(await web.auth.refresh()).toBe(true);
      expect(await web.auth.getAccessToken()).toBe('access-2');
      expect(web.calls[0]?.body).toEqual({ clientKind: 'web', clientInstanceId: 'inst-1', workstationId: null });
      expect(web.api.request.mock.calls[0]?.[2]).toMatchObject({
        headers: { 'X-Watchpoint-Csrf': 'csrf-1' },
        anonymous: true,
      });
      expect(web.store.loadRefreshToken).not.toHaveBeenCalled();
      expect(web.store.saveRefreshToken).not.toHaveBeenCalled();

      // Another tab was first: it comes again with the cookie of that one.
      const other = new ApiError({ status: 409, code: 'identity.refresh.superseded' });
      web.api.request.mockImplementationOnce(() => {
        web.store.csrfToken = () => 'csrf-2';
        return Promise.reject(other);
      });
      const again = web.auth.refresh();
      await vi.advanceTimersByTimeAsync(1_000);
      expect(await again).toBe(true);
      expect(web.api.request.mock.lastCall?.[2]).toMatchObject({ headers: { 'X-Watchpoint-Csrf': 'csrf-2' } });

      // First twice in a row: the session of this tab goes on all the same; one that has ended does not.
      answers['/api/v1/auth/refresh'] = other;
      const twice = web.auth.refresh();
      await vi.advanceTimersByTimeAsync(1_000);
      expect(await twice).toBe(false);
      expect(web.auth.session).toBeDefined();
      answers['/api/v1/auth/refresh'] = new ApiError({ status: 401, code: 'identity.token.revoked' });
      expect(await web.auth.refresh()).toBe(false);
      expect(web.auth.session).toBeUndefined();
    } finally {
      vi.useRealTimers();
    }
  });

  describe('UIC-U-088 another tab renewed between the look at the readable cookie and the request', () => {
    const mismatch = () => new ApiError({ status: 403, code: 'identity.csrf.invalid' });

    /** The page reads `csrf-1`; the node accepts nothing but `csrf-2`, which the page can read from `freshAfterMs` on. */
    function twoTabs(freshAfterMs: number) {
      const web = setup('web', {});
      let cookie = 'csrf-1';
      web.store.csrfToken = () => cookie;
      web.api.request.mockImplementation(((
        _method: string,
        _path: string,
        init: { headers: Record<string, string> },
      ) => {
        setTimeout(() => {
          cookie = 'csrf-2';
        }, freshAfterMs);
        return init.headers['X-Watchpoint-Csrf'] === 'csrf-2'
          ? Promise.resolve({ ...tokens(2), refreshToken: null })
          : Promise.reject(mismatch());
      }) as never);
      return web;
    }

    it.each([0, 200, 600])(
      'UIC-U-088 comes again with the new value, there after %i ms, and stays signed in',
      async (ms) => {
        vi.useFakeTimers();
        try {
          const web = twoTabs(ms);
          const asked = web.auth.refresh();
          await vi.advanceTimersByTimeAsync(3_000);
          expect(await asked).toBe(true);
          expect(web.auth.session?.sessionId).toBe('session-1');
        } finally {
          vi.useRealTimers();
        }
      },
    );

    it('UIC-U-088 a refusal of the value the browser still has is final, and asked a few times only', async () => {
      vi.useFakeTimers();
      try {
        const web = setup('web', { '/api/v1/auth/refresh': mismatch() });
        web.store.csrfToken = () => 'csrf-1';
        const asked = web.auth.refresh();
        await vi.advanceTimersByTimeAsync(5_000);
        expect(await asked).toBe(false);
        expect(web.auth.refreshError).toMatchObject({ code: 'identity.csrf.invalid' });
        expect(web.calls.length).toBeLessThanOrEqual(5);
      } finally {
        vi.useRealTimers();
      }
    });

    it('UIC-U-088 another tab signed out meanwhile: nothing more is asked', async () => {
      vi.useFakeTimers();
      try {
        const web = setup('web', {});
        let cookie: string | undefined = 'csrf-1';
        web.store.csrfToken = () => cookie;
        web.api.request.mockImplementation(() => {
          cookie = undefined;
          return Promise.reject(mismatch());
        });
        const asked = web.auth.refresh();
        await vi.advanceTimersByTimeAsync(5_000);
        expect(await asked).toBe(false);
        expect(web.api.request).toHaveBeenCalledTimes(1);
      } finally {
        vi.useRealTimers();
      }
    });
  });

  describe('UIC-U-079 only an answer that says no ends the session', () => {
    it.each([
      ['no answer', new NetworkError('away')],
      ['too many requests', new ApiError({ status: 429, code: 'common.rate_limited' })],
      ['a time limit of something in between', new ApiError({ status: 408, code: 'common.internal' })],
    ])('UIC-U-079 %s keeps it, and the stored token', async (_name, answer) => {
      for (const kind of ['desktop', 'web'] as const) {
        const answers: Record<string, unknown> = { '/api/v1/auth/refresh': tokens(1) };
        const { auth, store } = setup(kind, answers, 'stored');
        store.csrfToken = () => 'csrf';
        await auth.refresh();
        answers['/api/v1/auth/refresh'] = answer;
        expect(await auth.refresh()).toBe(false);

        expect(auth.session?.sessionId).toBe('session-1');
        expect(store.saveRefreshToken).not.toHaveBeenCalledWith(undefined);
        answers['/api/v1/auth/refresh'] = tokens(2);
        expect(await auth.refresh()).toBe(true);
      }
    });

    it('UIC-U-079 at the start the stored token stays for the next one', async () => {
      const { auth, store } = setup('desktop', { '/api/v1/auth/refresh': new NetworkError('away') }, 'stored');
      expect(await auth.refresh()).toBe(false);
      expect(auth.session).toBeUndefined();
      expect(store.saveRefreshToken).not.toHaveBeenCalled();
    });

    it('UIC-U-079 a node that takes the request and says nothing is not waited for without end', async () => {
      vi.useFakeTimers();
      try {
        const { auth, api } = setup('desktop', { '/api/v1/auth/refresh': tokens(1) }, 'stored');
        await auth.refresh();
        let signal: AbortSignal | undefined;
        api.request.mockImplementationOnce((_method: string, _path: string, init?: { signal?: AbortSignal }) => {
          signal = init?.signal;
          return new Promise((_resolve, reject) => {
            signal?.addEventListener('abort', () => {
              reject(new NetworkError('stopped'));
            });
          });
        });
        const waiting = auth.refresh();
        await vi.advanceTimersByTimeAsync(refreshLimitMs);
        expect(await waiting).toBe(false);
        expect(signal?.aborted).toBe(true);
        expect(auth.session?.sessionId).toBe('session-1');
      } finally {
        vi.useRealTimers();
      }
    });
  });

  it('IDN-U-170 a node that cannot check the session now (5xx) does not sign the user out; a refusal does', async () => {
    const answers: Record<string, unknown> = {
      '/api/v1/auth/sign-in': tokens(1),
      '/api/v1/auth/refresh': new ApiError({ status: 503, code: 'identity.sessions.unconfirmed' }),
    };
    const { auth, store } = setup('desktop', answers);
    await auth.signIn('admin', 'secret');

    expect(await auth.refresh()).toBe(false);
    answers['/api/v1/auth/refresh'] = new ApiError({ status: 500, code: 'common.internal' });
    expect(await auth.refresh()).toBe(false);
    expect(auth.session?.sessionId).toBe('session-1');
    expect(await auth.getAccessToken()).toBe('access-1');
    expect(store.saveRefreshToken).not.toHaveBeenCalledWith(undefined);

    answers['/api/v1/auth/refresh'] = tokens(2);
    expect(await auth.refresh()).toBe(true);
    expect(await auth.getAccessToken()).toBe('access-2');

    answers['/api/v1/auth/refresh'] = new ApiError({ status: 401, code: 'identity.refresh.invalid' });
    expect(await auth.refresh()).toBe(false);
    expect(auth.session).toBeUndefined();
  });

  it('UIC-U-071 the enrolment of a second factor signs in and gives the recovery codes', async () => {
    const { auth, calls } = setup('desktop', {
      '/api/v1/auth/sign-in': { next: 'mfaEnrolment', enrolmentToken: 'e-1' },
      '/api/v1/auth/mfa/enrol/totp': { secret: 'ABCD', otpAuthUri: 'otpauth://totp/x' },
      '/api/v1/auth/mfa/enrol/totp/confirm': { tokens: tokens(1), recoveryCodes: ['AAAAA-BBBBB'] },
    });
    expect(await auth.signIn('admin', 'secret')).toEqual({ status: 'mfaEnrolment', enrolmentToken: 'e-1' });
    expect(await auth.beginMfaEnrolment('e-1')).toEqual({ secret: 'ABCD', otpAuthUri: 'otpauth://totp/x' });
    expect(auth.session).toBeUndefined();

    const { result, recoveryCodes } = await auth.completeMfaEnrolment('e-1', '123456');
    expect(result.status).toBe('signed');
    expect(recoveryCodes).toEqual(['AAAAA-BBBBB']);
    expect(auth.session?.sessionId).toBe('session-1');
    expect(calls[2]).toMatchObject({ body: { enrolmentToken: 'e-1', code: '123456', clientKind: 'desktop' } });
  });

  it('UIC-U-026 sign-in handles the mfa and changePassword outcomes', async () => {
    const mfa = setup('web', {
      '/api/v1/auth/sign-in': { next: 'mfa', mfaToken: 'm-1', methods: ['totp'] },
      '/api/v1/auth/mfa/verify': tokens(1),
    });
    expect(await mfa.auth.signIn('admin', 'secret')).toEqual({ status: 'mfa', mfaToken: 'm-1', methods: ['totp'] });
    expect(mfa.auth.session).toBeUndefined();
    expect((await mfa.auth.verifyMfa('m-1', 'totp', '123456')).status).toBe('signed');
    expect(mfa.auth.session?.sessionId).toBe('session-1');

    const change = setup('web', {
      '/api/v1/auth/sign-in': { next: 'changePassword', changeToken: 'c-1' },
      '/api/v1/auth/change-password': tokens(1),
    });
    expect(await change.auth.signIn('admin', 'secret')).toEqual({ status: 'changePassword', changeToken: 'c-1' });
    expect((await change.auth.changePassword('c-1', 'new-secret')).status).toBe('signed');
    expect(change.calls[1]).toMatchObject({ body: { changeToken: 'c-1', new: 'new-secret' } });
  });

  it('DSK-U-036 the name of the computer goes with a sign-in only, and only when the shell gave one', async () => {
    const named = setup('desktop', { '/api/v1/auth/sign-in': tokens(1), '/api/v1/auth/refresh': tokens(2) });
    const auth = createAuthProvider(
      named.api,
      named.store,
      { kind: 'desktop', clientInstanceId: 'inst-1', appVersion: '1.0.0', workstationName: 'OPS-PC-01' },
      { now: () => 2_000_000 },
    );
    await auth.signIn('admin', 'pw');
    await auth.refresh();
    expect(named.calls.map((call) => (call.body as { workstationName?: string }).workstationName)).toEqual([
      'OPS-PC-01',
      undefined,
    ]);
    const { auth: without, calls } = setup('desktop', { '/api/v1/auth/sign-in': tokens(1) });
    await without.signIn('admin', 'pw');
    expect(Object.keys(calls[0]?.body as object)).not.toContain('workstationName');
  });

  it('DSK-U-032 an enrolled desktop signs in with the workstation certificate, else the ordinary way', async () => {
    const signedIn = (answer: { status: number; body?: unknown }) => {
      const sent: unknown[] = [];
      const ordinary = setup('desktop', { '/api/v1/auth/sign-in': tokens(2) });
      const auth = createAuthProvider(
        ordinary.api,
        ordinary.store,
        { kind: 'desktop', clientInstanceId: 'inst-1', appVersion: '1.0.0', workstationId: 'WKS-7' },
        {
          now: () => 2_000_000,
          signInWithCertificate: (body) => {
            sent.push(body);
            return Promise.resolve(answer);
          },
        },
      );
      return { auth, sent, calls: ordinary.calls };
    };

    const certificate = signedIn({ status: 200, body: tokens(1) });
    await certificate.auth.signIn('admin', 'pw');
    expect(certificate.sent).toEqual([
      { login: 'admin', password: 'pw', clientKind: 'desktop', clientInstanceId: 'inst-1', workstationId: 'WKS-7' },
    ]);
    expect(certificate.calls).toEqual([]);
    expect(await certificate.auth.getAccessToken()).toBe('access-1');

    for (const fallback of [
      { status: 0 },
      { status: 401, body: { code: 'identity.signin.workstation_certificate_invalid' } },
    ]) {
      const ordinary = signedIn(fallback);
      await ordinary.auth.signIn('admin', 'pw');
      expect(ordinary.calls.map((call) => call.path)).toEqual(['/api/v1/auth/sign-in']);
      expect(await ordinary.auth.getAccessToken()).toBe('access-2');
    }

    const wrong = signedIn({ status: 401, body: { code: 'identity.signin.invalid_credentials' } });
    await expect(wrong.auth.signIn('admin', 'bad')).rejects.toMatchObject({
      status: 401,
      code: 'identity.signin.invalid_credentials',
    });
    expect(wrong.calls).toEqual([]);
  });

  it('UIC-U-027 sign-out clears the session and calls the API', async () => {
    const { auth, calls, store } = setup('desktop', {
      '/api/v1/auth/sign-in': tokens(1),
      '/api/v1/auth/sign-out': undefined,
    });
    await auth.signIn('admin', 'secret');
    const seen: (string | undefined)[] = [];
    auth.subscribe((s) => seen.push(s?.sessionId));

    await auth.signOut();

    expect(calls.at(-1)).toMatchObject({ method: 'POST', path: '/api/v1/auth/sign-out' });
    expect(auth.session).toBeUndefined();
    expect(await auth.getAccessToken()).toBeUndefined();
    expect(store.saveRefreshToken).toHaveBeenLastCalledWith(undefined);
    expect(seen).toEqual([undefined]);
  });

  it('UIC-U-007 refresh is single-flight and a failed refresh clears the session and reports onUnauthorized', async () => {
    const failure = new ApiError({ status: 401, code: 'identity.refresh.invalid' });
    const onUnauthorized = vi.fn();
    const api = { request: vi.fn(() => Promise.reject(failure)) };
    const store: PlatformTokenStore = {
      loadRefreshToken: () => Promise.resolve('r'),
      saveRefreshToken: () => Promise.resolve(),
    };
    const auth = createAuthProvider(
      api,
      store,
      { kind: 'desktop', clientInstanceId: 'i', appVersion: '1' },
      { onUnauthorized },
    );

    const results = await Promise.all([auth.refresh(), auth.refresh()]);

    expect(results).toEqual([false, false]);
    expect(api.request).toHaveBeenCalledTimes(1);
    expect(onUnauthorized).toHaveBeenCalledTimes(1);
  });
});

describe('UIC-U-080 the start of the app', () => {
  it('UIC-U-080 asks once when there is nothing to wait for', async () => {
    const good = setup('desktop', { '/api/v1/auth/refresh': tokens(1) }, 'stored');
    expect(await Promise.all([good.auth.resume(), good.auth.resume()])).toEqual([true, true]);
    expect(await good.auth.resume()).toBe(true);
    expect(good.calls).toHaveLength(1);

    const away = setup('desktop', { '/api/v1/auth/refresh': new NetworkError('away') }, 'stored');
    expect(await away.auth.resume()).toBe(false);
    expect(await away.auth.resume()).toBe(false);
    expect(away.calls).toHaveLength(1);

    const none = setup('desktop', {}, undefined);
    expect(await none.auth.resume()).toBe(false);
    expect(none.calls).toHaveLength(0);
  });
});
