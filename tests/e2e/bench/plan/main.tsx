/// <reference types="vite/client" />
// The plan screen with a faked server and faked live data, for the measurements of run.ts (SYN-U-053…055). Not a test
// of behaviour: nothing here is checked but what the browser can do with it.
import { createApiClient, createAuthProvider, type AuthProvider } from '@watchpoint/api-client';
import { initI18n } from '@watchpoint/i18n';
import type { LiveClient, SubscriptionHandlers } from '@watchpoint/live';
import { OperationApp, createLiveStatusFeed, createSessionEvents, synopticsExtension } from '@watchpoint/operation';
import { applyTheme } from '@watchpoint/ui';
import { createRoot } from 'react-dom/client';
import '../../../../src/ui/apps/desktop-ui/src/styles.css';

declare global {
  interface Window {
    /** When the application was started. */
    startedAt: number;
    /** Sends state changes of random followed devices for a while. */
    load(perSecond: number, seconds: number): void;
  }
}

const count = Number(new URLSearchParams(location.search).get('devices') ?? 2000);
const columns = Math.ceil(Math.sqrt(count * 1.6));
const plan = {
  schemaVersion: 1,
  id: 'p1',
  kind: 'plan',
  name: { en: 'Bench' },
  canvas: { width: 80 + columns * 48, height: 80 + Math.ceil(count / columns) * 48 },
  // Every symbol is drawn, however far out.
  settings: { lod: { symbolsFrom: 0, labelsFrom: 0.6 } },
  layers: [{ id: 'l', name: {} }],
  elements: Array.from({ length: count }, (_, i) => ({
    id: `e${String(i)}`,
    type: 'device',
    layer: 'l',
    device: `d${String(i)}`,
    x: 40 + (i % columns) * 48,
    y: 40 + Math.floor(i / columns) * 48,
    label: { en: `Door ${String(i)}` },
  })),
};

const symbol =
  '<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64"><rect x="8" y="4" width="48" height="56" rx="6" fill="#9ca3af"/><circle cx="44" cy="34" r="5" fill="#111"/></svg>';
const json = (body: unknown) => new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });
const server: typeof fetch = (input, init) => {
  const path = new URL(new Request(input, init).url).pathname;
  if (path.endsWith('/sign-in') || path.endsWith('/refresh')) {
    const user = { id: 'u', login: 'bench', displayName: 'Bench', culture: 'en' };
    return Promise.resolve(json({ accessToken: 'x', refreshToken: 'y', expiresIn: 900, user }));
  }
  if (path.endsWith('/me/permissions')) {
    return Promise.resolve(json({ permissions: ['operate.devices.view'] }));
  }
  if (path === '/api/v1/synoptics/p1') {
    return Promise.resolve(json({ version: 1, document: plan }));
  }
  if (path.includes('/symbols/')) {
    return Promise.resolve(new Response(symbol, { headers: { 'Content-Type': 'image/svg+xml' } }));
  }
  return Promise.resolve(json({ items: [], nextCursor: null }));
};

interface Subscription {
  topic: string;
  filter: { ids?: string[] };
  handlers: SubscriptionHandlers<unknown, unknown>;
}
const subscriptions: Subscription[] = [];
const states = ['normal', 'alarm', 'fault', 'warning'] as const;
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
  subscribe(topic: string, filter: unknown, handlers: SubscriptionHandlers<unknown, unknown>) {
    const subscription = { topic, filter: filter as Subscription['filter'], handlers };
    subscriptions.push(subscription);
    setTimeout(() => {
      if (topic === 'synoptics') {
        handlers.onSnapshot([{ id: 'p1', version: 1, view: 'a', removed: false }], 1, true);
      } else if (topic === 'devices') {
        handlers.onSnapshot((subscription.filter.ids ?? []).map(state), 1, true);
      }
    });
    return {
      lastSequence: 0,
      update: (next: unknown) => {
        subscription.filter = next as Subscription['filter'];
        return Promise.resolve();
      },
      close: () => Promise.resolve(),
    };
  },
} as unknown as LiveClient;

window.load = (perSecond, seconds) => {
  let sequence = 2;
  const timer = setInterval(() => {
    const devices = subscriptions.find((s) => s.topic === 'devices');
    const ids = devices?.filter.ids ?? [];
    for (let i = 0; i < perSecond / 20; i += 1) {
      const id = ids[Math.floor(Math.random() * ids.length)];
      if (devices !== undefined && id !== undefined) {
        sequence += 1;
        const overall = states[Math.floor(Math.random() * states.length)];
        devices.handlers.onDelta({ id, seq: sequence, changed: {}, overall }, sequence);
      }
    }
  }, 50);
  setTimeout(() => {
    clearInterval(timer);
  }, seconds * 1000);
};

async function start() {
  const holder: { auth?: AuthProvider } = {};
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
    language: () => 'en',
    fetch: server,
    auth: {
      getAccessToken: () => holder.auth?.getAccessToken() ?? Promise.resolve(undefined),
      refresh: () => Promise.resolve(false),
    } as AuthProvider,
  });
  const auth = createAuthProvider(api, platform.tokenStore, {
    kind: 'desktop',
    clientInstanceId: 'bench',
    appVersion: '1',
  });
  holder.auth = auth;
  await auth.signIn('bench', 'bench');
  await initI18n({ culture: 'en', fetchTypesBundle: () => Promise.resolve({}) });
  applyTheme('dark');
  const root = document.getElementById('root');
  if (root === null) {
    return;
  }
  window.startedAt = performance.now();
  createRoot(root).render(
    <OperationApp
      platform={platform}
      api={api}
      auth={auth}
      live={live}
      sessionEvents={createSessionEvents()}
      liveStatus={createLiveStatusFeed()}
      initialEntries={['/synoptics/p1']}
      extensions={[synopticsExtension]}
    />,
  );
}

void start();
