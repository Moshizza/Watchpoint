/// <reference types="vite/client" />
// The editor of a plan with a faked server, for the measurements of run.ts (spec SYN §9). Nothing is checked here but
// what the browser can do with it.
import { createApiClient, createAuthProvider, type AuthProvider } from '@watchpoint/api-client';
import { initI18n } from '@watchpoint/i18n';
import type { LiveClient } from '@watchpoint/live';
import { OperationApp, createLiveStatusFeed, createSessionEvents } from '@watchpoint/operation';
import { applyTheme } from '@watchpoint/ui';
import { createRoot } from 'react-dom/client';
import { configurationExtension } from '../../../../src/ui/packages/configuration/src/index.ts';
import '../../../../src/ui/apps/desktop-ui/src/styles.css';

const query = new URLSearchParams(location.search);
const count = Number(query.get('elements') ?? 2000);
const culture = query.get('culture') ?? 'en';
const columns = Math.ceil(Math.sqrt(count * 1.6));
const kinds = (i: number) =>
  i % 4 === 3
    ? { type: 'shape', shape: 'rect', w: 36, h: 24, fill: '#3b82f6', stroke: '#1e3a8a' }
    : { type: 'device', device: `d${String(i)}`, label: { en: `Door ${String(i)}` } };
const plan = {
  schemaVersion: 1,
  id: 'p1',
  kind: 'plan',
  name: { en: 'Bench' },
  canvas: { width: 80 + columns * 48, height: 80 + Math.ceil(count / columns) * 48 },
  layers: [{ id: 'l', name: {} }],
  elements: Array.from({ length: count }, (_, i) => ({
    id: `e${String(i)}`,
    layer: 'l',
    x: 40 + (i % columns) * 48,
    y: 40 + Math.floor(i / columns) * 48,
    ...kinds(i),
  })),
};
const draft = {
  id: 'd1',
  name: { default: 'Bench', translations: {} },
  owner: 'u',
  collaborators: [],
  status: 'open',
  entries: [],
  problems: [],
  errors: 0,
  warnings: 0,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
  version: 1,
};
const symbol =
  '<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64"><rect x="8" y="4" width="48" height="56" rx="6" fill="#9ca3af"/><circle cx="44" cy="34" r="5" fill="#111"/></svg>';
const json = (body: unknown) => new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });
const server: typeof fetch = async (input, init) => {
  const request = new Request(input, init);
  const path = new URL(request.url).pathname;
  if (path.endsWith('/sign-in') || path.endsWith('/refresh')) {
    const user = { id: 'u', login: 'bench', displayName: 'Bench', culture };
    return json({ accessToken: 'x', refreshToken: 'y', expiresIn: 900, user });
  }
  if (path.endsWith('/me/permissions')) {
    return json({ permissions: ['operate.devices.view', 'config.synoptics.view', 'config.synoptics.edit'] });
  }
  if (path.includes('/symbols/')) {
    return new Response(symbol, { headers: { 'Content-Type': 'image/svg+xml' } });
  }
  if (path.includes('/objects/')) {
    return json({ source: 'live', document: { version: 1, content: plan }, liveVersion: 1 });
  }
  if (path.endsWith('/entries')) {
    await request.text();
    draft.version += 1;
    return json({ draft, problems: [] });
  }
  if (path === '/api/v1/drafts') {
    return json({ items: [] });
  }
  if (path.startsWith('/api/v1/drafts/')) {
    return json(draft);
  }
  if (path.includes('/locks/')) {
    return json({ id: 'lock', user: 'u', acquiredAt: '2026-01-01T00:00:00Z', expiresAt: '2036-01-01T00:00:00Z' });
  }
  return json({ items: [], nextCursor: null });
};

const state = (id: string) => ({
  id,
  displayName: id,
  kind: 'device',
  typeId: 'ac.door',
  typeVersion: '1.0.0',
  overall: 'normal',
  underlying: 'normal',
  cause: null,
  serverUnavailable: false,
  health: { connectivity: 'online' },
  properties: {},
  sequence: 1,
  updatedAt: '',
});
const live = {
  status: 'connected',
  serverTimeOffsetMs: 0,
  onRightsChanged: () => () => undefined,
  subscribe(
    topic: string,
    filter: { ids?: string[] },
    handlers: { onSnapshot(items: unknown[], s: number, l: boolean): void },
  ) {
    const answer = (of: { ids?: string[] }) => {
      setTimeout(() => {
        if (topic === 'devices') {
          handlers.onSnapshot((of.ids ?? []).map(state), 1, true);
        }
      });
    };
    answer(filter);
    return {
      lastSequence: 0,
      update: (next: unknown) => {
        answer(next as { ids?: string[] });
        return Promise.resolve();
      },
      close: () => Promise.resolve(),
    };
  },
} as unknown as LiveClient;

async function start() {
  const holder: { auth?: AuthProvider } = {};
  localStorage.setItem('config.activeDraft.u', 'd1');
  const platform = {
    kind: 'desktop' as const,
    tokenStore: { loadRefreshToken: () => Promise.resolve(undefined), saveRefreshToken: () => Promise.resolve() },
    serverProfile: () => ({ baseUrl: location.origin }),
    playSound: () => ({ stop: () => undefined }),
    storage: {
      get: (key: string) => localStorage.getItem(key),
      set: (key: string, value: string) => {
        localStorage.setItem(key, value);
      },
    },
  };
  const api = createApiClient({
    baseUrl: location.origin,
    language: () => culture,
    fetch: server,
    auth: {
      getAccessToken: () => holder.auth?.getAccessToken() ?? Promise.resolve(undefined),
      refresh: () => Promise.resolve(false),
    } as AuthProvider,
  });
  const auth = createAuthProvider(api, platform.tokenStore, {
    kind: 'desktop',
    clientInstanceId: 'b',
    appVersion: '1',
  });
  holder.auth = auth;
  await auth.signIn('bench', 'bench');
  await initI18n({ culture, fetchTypesBundle: () => Promise.resolve({}) });
  applyTheme('light');
  const root = document.getElementById('root');
  if (root !== null) {
    window.startedAt = performance.now();
    createRoot(root).render(
      <OperationApp
        platform={platform}
        api={api}
        auth={auth}
        live={live}
        sessionEvents={createSessionEvents()}
        liveStatus={createLiveStatusFeed()}
        initialEntries={['/config/synoptics/p1']}
        extensions={[configurationExtension]}
      />,
    );
  }
}

void start();
