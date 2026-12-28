import type { AuthProvider } from './auth.ts';

/** A scripted transport that records every request it receives (tests only). */
export function scriptedTransport(...answers: (Response | Error | ((request: Request) => Response))[]) {
  const requests: Request[] = [];
  const fetchFn = (request: Request): Promise<Response> => {
    requests.push(request);
    const next = answers[Math.min(requests.length, answers.length) - 1];
    if (next instanceof Error) {
      return Promise.reject(next);
    }
    if (typeof next === 'function') {
      return Promise.resolve(next(request));
    }
    return Promise.resolve(next ? next.clone() : new Response('{}', { status: 200 }));
  };
  return { requests, fetch: fetchFn };
}

export function problem(status: number, code: string, extra: Record<string, unknown> = {}): Response {
  return new Response(
    JSON.stringify({ status, code, messageKey: `errors.${code}`, args: {}, traceId: 'trace-1', ...extra }),
    {
      status,
      headers: { 'Content-Type': 'application/problem+json' },
    },
  );
}

export function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

/** An {@link AuthProvider} whose token and refresh are controlled by the test. */
export function fakeAuth(overrides: Partial<AuthProvider> = {}): AuthProvider & { token: string } {
  const auth: AuthProvider & { token: string } = {
    token: 'token-1',
    getAccessToken(): Promise<string | undefined> {
      return Promise.resolve(auth.token);
    },
    refresh: () => Promise.resolve(true),
    resume: () => Promise.resolve(true),
    signIn: () => Promise.reject(new Error('not used')),
    verifyMfa: () => Promise.reject(new Error('not used')),
    beginMfaEnrolment: () => Promise.reject(new Error('not used')),
    completeMfaEnrolment: () => Promise.reject(new Error('not used')),
    changePassword: () => Promise.reject(new Error('not used')),
    unlock: () => Promise.reject(new Error('not used')),
    exchangeExternal: () => Promise.reject(new Error('not used')),
    signOut: () => Promise.resolve(),
    session: undefined,
    subscribe: () => () => undefined,
    ...overrides,
  };
  return auth;
}
