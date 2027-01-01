// Test helpers of the operation components (not exported by the package).
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, type RenderResult } from '@testing-library/react';
import { createApiClient, type AuthProvider } from '@watchpoint/api-client';
import { ApiClientProvider } from '@watchpoint/api-client/react';
import { initI18n, type SupportedCulture } from '@watchpoint/i18n';
import { LiveClientProvider } from '@watchpoint/live';
import { FakeLiveHub } from '@watchpoint/testing';
import type { ReactElement } from 'react';
import type { AvailableCommand, CommandItem } from './model.ts';
import { OperationContext, type OperationServices } from '../app/context.tsx';
import { createLiveStatusFeed, type LiveStatusFeed } from '../shared/liveStatus.ts';
import { MyCommandsProvider } from './MyCommands.tsx';

export interface RecordedRequest {
  method: string;
  path: string;
  url: URL;
  body: unknown;
}

type Handler = (request: RecordedRequest) => Response | Promise<Response>;

export function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

export function problem(status: number, code: string, args: Record<string, unknown> = {}): Response {
  return new Response(JSON.stringify({ status, code, messageKey: `errors.${code}`, args, traceId: 'trace-1' }), {
    status,
    headers: { 'Content-Type': 'application/problem+json' },
  });
}

/** A scripted REST server: `on('GET /api/v1/devices/:id/commands', handler)`; records every request. */
export function fakeServer() {
  const routes: { method: string; pattern: RegExp; handler: Handler }[] = [];
  const requests: RecordedRequest[] = [];
  const fetch = async (request: Request): Promise<Response> => {
    const url = new URL(request.url);
    const text = request.method === 'GET' ? '' : await request.clone().text();
    const recorded: RecordedRequest = {
      method: request.method,
      path: url.pathname,
      url,
      body: text === '' ? undefined : (JSON.parse(text) as unknown),
    };
    requests.push(recorded);
    const route = routes.find((r) => r.method === request.method && r.pattern.test(url.pathname));
    return route === undefined ? problem(404, 'common.not_found') : route.handler(recorded);
  };
  return {
    requests,
    fetch,
    on(route: string, handler: Handler) {
      const [method = 'GET', path = '/'] = route.split(' ');
      const pattern = new RegExp(`^${path.replace(/:[a-zA-Z]+/g, '[^/]+')}$`);
      routes.unshift({ method, pattern, handler });
    },
    /** Requests to `METHOD path-prefix`. */
    calls(method: string, prefix: string) {
      return requests.filter((r) => r.method === method && r.path.startsWith(prefix));
    },
  };
}

export type FakeServer = ReturnType<typeof fakeServer>;

const auth: AuthProvider = {
  getAccessToken: () => Promise.resolve('token-1'),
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
};

/** Device type texts of the tests (`types` namespace, spec SCM §3.2). */
export const typesBundle = {
  capabilities: {
    doorMode: {
      properties: { mode: { name: 'Mode', values: { unlocked: 'Unlocked', lockedDown: 'Locked down' } } },
      commands: { setMode: { name: 'Set mode', parameters: { mode: { name: 'Mode' }, silent: { name: 'Silent' } } } },
    },
    openable: {
      commands: {
        open: { name: 'Open', confirm: 'Open this door?' },
        release: { name: 'Release', parameters: { duration: { name: 'Duration' } } },
      },
      events: { forced: { title: 'Door forced by {by}' }, opened: { title: 'Opened by {holderName}' } },
    },
    armable: {
      commands: { disarm: { name: 'Disarm', confirm: 'Disarm this area?' } },
      events: {
        armed: { title: 'Area armed ({mode})', titlePlain: 'Area armed' },
        disarmed: {
          title: '{by, select, other {Area disarmed by {by}, {mode}}}',
          titlePlain: 'Area disarmed',
        },
      },
    },
    video: {
      events: {
        motion: { name: 'Motion', title: 'Motion detected ({source})' },
        nameless: { title: 'Seen by {source}' },
      },
    },
  },
};

export interface OperationRender extends RenderResult {
  server: FakeServer;
  live: FakeLiveHub;
  liveStatus: LiveStatusFeed;
  queryClient: QueryClient;
}

/** Renders `ui` with the API client, the fake live hub, `MyCommandsProvider` and i18n (with {@link typesBundle}). */
export async function renderOperation(
  ui: ReactElement,
  options: { server?: FakeServer; live?: FakeLiveHub; culture?: SupportedCulture } = {},
): Promise<OperationRender> {
  const server = options.server ?? fakeServer();
  const live = options.live ?? new FakeLiveHub();
  await initI18n({ culture: options.culture ?? 'en', fetchTypesBundle: () => Promise.resolve(typesBundle) });
  const api = createApiClient({ baseUrl: 'http://wp.test', auth, language: () => 'en', fetch: server.fetch });
  const liveStatus = createLiveStatusFeed();
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const result = render(
    <QueryClientProvider client={queryClient}>
      <ApiClientProvider client={api}>
        <LiveClientProvider client={live}>
          <OperationContext.Provider value={{ liveStatus } as OperationServices}>
            <MyCommandsProvider>{ui}</MyCommandsProvider>
          </OperationContext.Provider>
        </LiveClientProvider>
      </ApiClientProvider>
    </QueryClientProvider>,
  );
  return { ...result, server, live, liveStatus, queryClient };
}

export function available(command: string, overrides: Partial<AvailableCommand> = {}): AvailableCommand {
  return {
    command,
    parameters: { type: 'object', properties: {} },
    effectiveRisk: 'normal',
    requiresReason: false,
    requiresStepUp: false,
    requiresApproval: false,
    batchable: true,
    ...overrides,
  };
}

let sequence = 0;

export function commandItem(overrides: Partial<CommandItem> = {}): CommandItem {
  sequence += 1;
  return {
    id: `cmd-${sequence}`,
    clientCommandId: null,
    groupId: null,
    deviceId: 'dev-1',
    command: 'openable.open',
    state: 'queued',
    issuerUser: 'user-1',
    issuer: { type: 'user' },
    arguments: {},
    reason: null,
    effectiveRisk: 'normal',
    priority: 'normal',
    requestedAt: `2026-12-09T10:00:${String(sequence % 60).padStart(2, '0')}.000Z`,
    queuedAt: null,
    dispatchedAt: null,
    completedAt: null,
    verifiedAt: null,
    expiresAt: '2026-12-09T10:05:00.000Z',
    approvalExpiresAt: null,
    approvedBy: null,
    issuerUserName: null,
    approvedByName: null,
    attempt: 1,
    failure: null,
    ...overrides,
  };
}
