import { createApiClient, createAuthProvider, type AuthProvider } from '@watchpoint/api-client';
import { initI18n } from '@watchpoint/i18n';
import { FakeLiveHub } from '@watchpoint/testing';
import { act, render, type RenderResult } from '@testing-library/react';
import { OperationApp, type OperationAppProps } from '../app/OperationApp.tsx';
import type { OperationExtension } from '../app/extensions.ts';
import type { OperationPlatform } from '../platform.ts';
import { createLiveStatusFeed, type LiveStatusFeed } from '../shared/liveStatus.ts';
import { createSessionEvents, type SessionEvents } from '../shared/session.ts';

export type Handler = (call: {
  url: URL;
  request: Request;
  params: Record<string, string>;
  body: unknown;
}) => Response | object | Promise<Response | object>;

export function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

export function problem(status: number, code: string, extra: Record<string, unknown> = {}): Response {
  return json({ status, code, messageKey: `errors.${code}`, args: {}, traceId: 'trace-1', ...extra }, status);
}

export const page = <T,>(items: T[], nextCursor: string | null = null) => ({ items, nextCursor });

/** A fake REST server: routes are keyed `"GET /api/v1/devices/{id}"`. */
export function fakeServer(routes: Record<string, Handler>) {
  const compiled = Object.entries(routes).map(([key, handler]) => {
    const [method = '', path = ''] = key.split(' ');
    const names: string[] = [];
    const pattern = new RegExp(
      '^' +
        path.replace(/\{(\w+)\}/g, (_m, name: string) => {
          names.push(name);
          return '([^/]+)';
        }) +
        '$',
    );
    return { method, pattern, names, handler };
  });
  const requests: { method: string; url: URL; body: unknown }[] = [];
  const fetchFn = async (request: Request): Promise<Response> => {
    const url = new URL(request.url);
    const text = request.method === 'GET' ? '' : await request.clone().text();
    // JSON bodies are parsed; others (CSV/XLSX uploads) are kept as text.
    const isJson = (request.headers.get('Content-Type') ?? 'application/json').includes('json');
    const body: unknown = text ? (isJson ? (JSON.parse(text) as unknown) : text) : undefined;
    requests.push({ method: request.method, url, body });
    for (const route of compiled) {
      const match = route.pattern.exec(url.pathname);
      if (route.method === request.method && match) {
        const params = Object.fromEntries(route.names.map((name, i) => [name, decodeURIComponent(match[i + 1] ?? '')]));
        const answer = await route.handler({ url, request, params, body });
        return answer instanceof Response ? answer : json(answer);
      }
    }
    return problem(404, 'registry.device.not_found');
  };
  return { fetch: fetchFn, requests };
}

export const tokens = (login = 'admin') => ({
  accessToken: 'access-1',
  accessExpiresAt: new Date(Date.now() + 600_000).toISOString(),
  refreshToken: 'refresh-1',
  refreshExpiresAt: new Date(Date.now() + 86_400_000).toISOString(),
  sessionId: 'session-1',
  user: { id: 'user-1', login, displayName: 'Administrator', language: 'en', timeZone: null },
});

export function memoryStorage(initial: Record<string, string> = {}) {
  const data = new Map(Object.entries(initial));
  return {
    data,
    get: (key: string) => data.get(key) ?? null,
    set: (key: string, value: string) => {
      data.set(key, value);
    },
  };
}

export interface HarnessOptions {
  routes?: Record<string, Handler>;
  culture?: 'en' | 'fr' | 'ar' | 'en-XA' | 'ar-XB';
  initialEntries?: OperationAppProps['initialEntries'];
  signedIn?: boolean;
  extensions?: OperationExtension[];
  /** The idle time that the node gives with the tokens; none: the screen never locks. */
  idleLockMs?: number | null;
  /** The page is loaded again: the session comes from the refresh token. */
  restored?: boolean;
  storage?: Record<string, string>;
  typesBundle?: object;
  /** Overrides of the fake platform adapter (kind, sounds, notifications, windows…). */
  platform?: Partial<OperationPlatform>;
  layout?: OperationAppProps['layout'];
  navigation?: OperationAppProps['navigation'];
}

export interface Harness extends RenderResult {
  server: ReturnType<typeof fakeServer>;
  live: FakeLiveHub;
  auth: AuthProvider;
  storage: ReturnType<typeof memoryStorage>;
  sessionEvents: SessionEvents;
  liveStatus: LiveStatusFeed;
  platform: OperationPlatform;
}

/** Renders the operation app against a fake REST server and a fake live hub. */
export async function renderOperation(options: HarnessOptions = {}): Promise<Harness> {
  const withIdle = () => ({
    ...tokens(),
    ...(options.idleLockMs === undefined
      ? {}
      : { idleLock: { seconds: options.idleLockMs === null ? null : options.idleLockMs / 1_000, password: true } }),
  });
  const server = fakeServer({
    'GET /api/v1/system/info': () => ({
      product: 'Watchpoint',
      version: '1.0.0',
      siteName: 'Main campus',
      supportedCultures: ['en', 'fr', 'ar'],
    }),
    'POST /api/v1/auth/sign-in': withIdle,
    'POST /api/v1/auth/refresh': withIdle,
    'POST /api/v1/auth/unlock': () => ({ unlocked: true, next: null }),
    'POST /api/v1/auth/sign-out': () => new Response(null, { status: 204 }),
    ...options.routes,
  });
  const storage = memoryStorage(options.storage);
  const platform: OperationPlatform = {
    kind: 'desktop',
    tokenStore: {
      loadRefreshToken: () => Promise.resolve(options.restored ? 'refresh-0' : undefined),
      saveRefreshToken: () => Promise.resolve(),
    },
    serverProfile: () => ({ baseUrl: 'https://wp.test' }),
    playSound: () => ({ stop: () => undefined }),
    storage,
    ...options.platform,
  };
  const holder: { auth?: AuthProvider } = {};
  const api = createApiClient({
    baseUrl: 'https://wp.test',
    auth: {
      getAccessToken: () => holder.auth?.getAccessToken() ?? Promise.resolve(undefined),
      refresh: () => holder.auth?.refresh() ?? Promise.resolve(false),
    } as AuthProvider,
    language: () => 'en',
    fetch: server.fetch,
  });
  const auth = createAuthProvider(api, platform.tokenStore, {
    kind: platform.kind,
    clientInstanceId: 'test',
    appVersion: '1',
  });
  holder.auth = auth;
  if (options.signedIn) {
    await auth.signIn('admin', 'secret');
  }
  await initI18n({
    culture: options.culture ?? 'en',
    fetchTypesBundle: () => Promise.resolve(options.typesBundle ?? {}),
  });
  const live = new FakeLiveHub();
  const sessionEvents = createSessionEvents();
  const liveStatus = createLiveStatusFeed();
  const props: OperationAppProps = {
    platform,
    api,
    auth,
    live,
    sessionEvents,
    liveStatus,
    initialEntries: options.initialEntries ?? ['/explore'],
    ...(options.extensions ? { extensions: options.extensions } : {}),
    ...(options.layout === undefined ? {} : { layout: options.layout }),
    ...(options.navigation === undefined ? {} : { navigation: options.navigation }),
  };
  const result = render(<OperationApp {...props} />);
  if (options.signedIn) {
    // The page asks first whether the session is locked (UIO §4.2).
    await act(async () => {
      await Promise.resolve();
    });
  }
  return Object.assign(result, { server, live, auth, storage, sessionEvents, liveStatus, platform });
}
