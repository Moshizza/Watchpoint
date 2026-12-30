import { expect, test } from '@playwright/test';
import { ApiError, type ApiClient } from '@watchpoint/api-client';
import { readFile } from 'node:fs/promises';
import { startNode, type RunningNode } from '../../e2e/harness/index.ts';
import { signIn, until, type SignedClient } from './support.ts';

// Integration matrix §2.12, X-UIC-API-C-001..003: the generated TypeScript client and the auth provider against a
// real node (the e2e harness node, seed m1-basic: one embedded simulator connection, auto-imported).

test.describe.configure({ mode: 'serial' });

const openApi = new URL('../../../src/ui/packages/api-client/openapi/v1.json', import.meta.url);

/** The OpenAPI tags of the M1 modules (IDN, MOD, REG, IRT, STA, SEC, API jobs); later modules are not in M1. */
const m1Tags: ReadonlySet<string> = new Set([
  'Auth',
  'Connections',
  'Devices',
  'Discovered',
  'Jobs',
  'Locations',
  'Packages',
  'Servers',
  'Sessions',
  'Site',
  'States',
  'System',
  'Tags',
  'Types',
  'Users',
]);

/**
 * GET operations of the M1 tags that are browser redirects, not JSON reads (T3.07, IDN OIDC sign-in): `start` needs a
 * configured OIDC provider and `callback` a state issued by `start`, so without a real identity provider they answer
 * 404 and 401 as designed. They are left out of the sweep (T1.25c); IDN's own tests cover the OIDC flow.
 */
const redirectOnly: ReadonlySet<string> = new Set([
  '/api/v1/auth/oidc/{providerId}/start',
  '/api/v1/auth/oidc/callback',
]);

/** GETs of an object the seed cannot make (a bulk upgrade needs a second package version): an unknown id answers its code. */
const unseeded: ReadonlyMap<string, string> = new Map([
  ['/api/v1/connections/upgrades/{batchId}', 'irt.upgrade.batch_not_found'],
]);

interface Operation {
  readonly tags?: readonly string[];
  readonly parameters?: readonly { readonly name: string; readonly in: string }[];
}

let node: RunningNode;
let admin: SignedClient;

test.beforeAll(async () => {
  node = await startNode({ seed: 'm1-basic.json' });
  admin = await signIn(node.url);
});

test.afterAll(async () => {
  try {
    expect(await node.unexpectedErrors(), 'node logged unexpected errors').toEqual([]);
  } finally {
    await node.dispose();
  }
});

interface Page<T> {
  items: T[];
}

/** Untyped JSON read, for the seed values the typed calls below need as parameters. */
const read = async <T>(api: ApiClient, path: string) => (await api.request('GET', path)) as T;

/** Seed data for every path parameter of the M1 GET endpoints. */
async function pathValues(api: ApiClient): Promise<Map<string, string>> {
  const devices = await until(async () => {
    const page = await read<Page<{ id: string; nativeId: string | null; type: { id: string; version: string } }>>(
      api,
      '/api/v1/devices?limit=500',
    );
    return page.items.some((d) => d.type.id === 'ac.door') ? page.items : undefined;
  }, 'the simulator doors to be imported');
  const door = devices.find((d) => d.type.id === 'ac.door');
  if (door === undefined) {
    throw new Error('no door imported');
  }
  const definition = await read<{ capabilities?: unknown }>(
    api,
    `/api/v1/types/${door.type.id}/versions/${door.type.version}`,
  );
  const [capabilityId, capabilityVersion] = firstCapability(definition.capabilities);
  const location = (await read<Page<{ id: string }>>(api, '/api/v1/locations')).items[0];
  const server = (await read<Page<{ id: string }>>(api, '/api/v1/servers')).items[0];
  const connection = (await read<Page<{ id: string }>>(api, '/api/v1/connections')).items[0];
  const me = await read<{ user: { id: string } }>(api, '/api/v1/auth/me');
  if (location === undefined || server === undefined || connection === undefined) {
    throw new Error('the seed has no location, server or connection');
  }
  const job = (await api.request('POST', `/api/v1/connections/${connection.id}/discover`, { body: {} })) as {
    jobId: string;
  };

  return new Map([
    ['/api/v1/types/{id}/versions/{version}:id', door.type.id],
    ['/api/v1/types/{id}/versions/{version}:version', door.type.version],
    ['/api/v1/capabilities/{id}/versions/{version}:id', capabilityId],
    ['/api/v1/capabilities/{id}/versions/{version}:version', capabilityVersion],
    ['symbolId', door.type.id],
    ['state', 'normal'],
    ['culture', 'en'],
    ['/api/v1/locations/{id}:id', location.id],
    ['/api/v1/servers/{id}:id', server.id],
    ['/api/v1/devices/{id}:id', door.id],
    ['/api/v1/devices/{id}/children:id', door.id],
    ['/api/v1/devices/{id}/links:id', door.id],
    ['/api/v1/devices/{id}/state:id', door.id],
    ['/api/v1/connections/{id}/discovered:id', connection.id],
    ['/api/v1/connections/{id}/discovered/counts:id', connection.id],
    ['/api/v1/connections/{id}:id', connection.id],
    ['/api/v1/connections/{id}/events:id', connection.id],
    ['/api/v1/connections/{id}/diagnostics:id', connection.id],
    ['/api/v1/connections/{id}/deletion:id', connection.id],
    ['/api/v1/connections/{id}/protocol-trace:id', connection.id],
    ['/api/v1/connections/{id}/upgrade:id', connection.id],
    ['/api/v1/jobs/{id}:id', job.jobId],
    ['/api/v1/users/{id}:id', me.user.id],
    ['/api/v1/users/{id}/lockout:id', me.user.id],
    ['/api/v1/packages/{id}/versions/{version}:id', 'watchpoint.integration.simulator'],
    ['version', '1.0.0'],
    ['serverType', 'sim.server'],
    ['path', 'en.md'],
    ['id', 'watchpoint.integration.simulator'],
  ]);
}

/** The first capability of a type definition (`{ id: version }` or `{ id: { version } }`). */
function firstCapability(capabilities: unknown): [string, string] {
  const entries =
    capabilities !== null && typeof capabilities === 'object' && !Array.isArray(capabilities)
      ? Object.entries(capabilities)
      : [];
  const [id, value] = entries[0] ?? [];
  const version =
    typeof value === 'string'
      ? value
      : value !== null && typeof value === 'object' && 'version' in value
        ? String(value.version)
        : undefined;
  if (id === undefined || version === undefined) {
    throw new Error(`no capability with a version in ${JSON.stringify(capabilities)}`);
  }
  return [id, version];
}

test('X-UIC-API-C-001 generated client calls every M1 GET endpoint with seed data', async () => {
  const { api } = admin;
  const values = await pathValues(api);

  // Typed calls: these compile only against the committed OpenAPI document (`pnpm typecheck`).
  const site = await api.GET('/api/v1/site');
  expect(site.response.status).toBe(200);
  const doorId = values.get('/api/v1/devices/{id}:id') ?? '';
  const device = await api.GET('/api/v1/devices/{id}', { params: { path: { id: doorId } } });
  expect(device.response.status).toBe(200);
  const state = await api.GET('/api/v1/devices/{id}/state', { params: { path: { id: doorId } } });
  expect(state.response.status).toBe(200);
  const types = await api.GET('/api/v1/types');
  expect(types.response.status).toBe(200);

  // Every GET operation of the M1 tags, through the same generated client.
  const document = JSON.parse(await readFile(openApi, 'utf8')) as {
    paths: Record<string, Record<string, Operation>>;
  };
  const get = api.GET as unknown as (
    path: string,
    init: { params: { path: Record<string, string> }; parseAs: 'text' },
  ) => Promise<{ response: Response }>;
  const called: string[] = [];
  const failures: string[] = [];
  for (const [path, operations] of Object.entries(document.paths)) {
    const operation = operations['get'];
    if (operation === undefined || redirectOnly.has(path) || !(operation.tags ?? []).some((tag) => m1Tags.has(tag))) {
      continue;
    }
    const code = unseeded.get(path);
    if (code !== undefined) {
      const unknown = { batchId: '01900000-0000-7000-8000-000000000000' };
      const error = await get(path, { params: { path: unknown }, parseAs: 'text' }).then(
        () => 'no error',
        (thrown: unknown) => (thrown instanceof ApiError ? `${thrown.status} ${thrown.code}` : String(thrown)),
      );
      if (error !== `404 ${code}`) {
        failures.push(`${path}: ${error}`);
      }
      continue;
    }
    const params: Record<string, string> = {};
    for (const parameter of (operation.parameters ?? []).filter((p) => p.in === 'path')) {
      const value = values.get(`${path}:${parameter.name}`) ?? values.get(parameter.name);
      if (value === undefined) {
        failures.push(`${path}: no seed value for {${parameter.name}}`);
        continue;
      }
      params[parameter.name] = value;
    }
    try {
      const { response } = await get(path, { params: { path: params }, parseAs: 'text' });
      called.push(path);
      if (response.status < 200 || response.status > 299) {
        failures.push(`${path}: ${response.status}`);
      }
    } catch (error) {
      failures.push(`${path}: ${error instanceof ApiError ? `${error.status} ${error.code}` : String(error)}`);
    }
  }

  expect(failures, 'M1 GET endpoints that failed').toEqual([]);
  expect(called.length, 'M1 GET endpoints called').toBeGreaterThan(30);
});

/** Runs `call` and returns the {@link ApiError} it must throw. */
async function apiError(call: () => Promise<unknown>): Promise<ApiError> {
  try {
    await call();
  } catch (error) {
    if (error instanceof ApiError) {
      return error;
    }
    throw error;
  }
  throw new Error('the call succeeded; an ApiError was expected');
}

test('X-UIC-API-C-002 problem details parsed into ApiError', async () => {
  const { api } = admin;
  const values = await pathValues(api);
  const doorId = values.get('/api/v1/devices/{id}:id') ?? '';
  const serverId = values.get('/api/v1/servers/{id}:id') ?? '';
  const connectionId = values.get('/api/v1/connections/{id}:id') ?? '';

  const notFound = await apiError(() =>
    api.GET('/api/v1/devices/{id}', { params: { path: { id: crypto.randomUUID() } } }),
  );
  expect(notFound).toMatchObject({ status: 404, code: 'registry.device.not_found' });

  const conflict = await apiError(() =>
    api.request('POST', '/api/v1/registry/batch', {
      body: { changes: [{ op: 'deleteServer', id: serverId, deleteDevices: false }] },
    }),
  );
  expect(conflict).toMatchObject({ status: 409, code: 'registry.server.not_empty' });

  const stale = await apiError(() =>
    api.PATCH('/api/v1/devices/{id}', {
      params: { path: { id: doorId } },
      body: { name: 'Stale rename' } as never,
      headers: { 'If-Match': '"999999"' },
    }),
  );
  expect(stale).toMatchObject({ status: 412, code: 'common.version.conflict' });

  // A business rule (422): only a running (enabled) connection can be restarted.
  await api.request('POST', `/api/v1/connections/${connectionId}/stop`, { body: {} });
  try {
    const notRunning = await until(
      async () => {
        const error = await apiError(() =>
          api.request('POST', `/api/v1/connections/${connectionId}/restart`, { body: {} }),
        ).catch(() => undefined);
        return error?.status === 422 ? error : undefined;
      },
      'restarting the stopped connection to answer 422',
      15_000,
    );
    expect(notRunning).toMatchObject({ status: 422, code: 'irt.connection.not_running' });
    expect(notRunning.args).toMatchObject({ connection: connectionId });
  } finally {
    await api.request('POST', `/api/v1/connections/${connectionId}/start`, { body: {} });
  }

  // Field errors (README §6.2: validation answers 400 with `errors[]`).
  const invalid = await apiError(() =>
    api.request('POST', '/api/v1/registry/batch', { body: { changes: [{ op: 'noSuchOperation' }] } }),
  );
  expect(invalid.status).toBe(400);
  expect(invalid.fieldErrors.length, `field errors of ${invalid.code}`).toBeGreaterThan(0);
  for (const field of invalid.fieldErrors) {
    expect(field.path).toMatch(/^\/changes\/0/);
    expect(field.code).not.toBe('');
  }

  for (const error of [notFound, conflict, stale, invalid]) {
    expect(error.messageKey).toBe(`errors.${error.code}`);
    expect(error.traceId, `traceId of ${error.code}`).toBeTruthy();
  }
});

/** POST /auth/refresh outside the provider, to see whether a token is still accepted. */
async function refreshStatus(baseUrl: string, signed: SignedClient, refreshToken: string): Promise<number> {
  const response = await fetch(`${baseUrl}/api/v1/auth/refresh`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({
      refreshToken,
      clientKind: signed.client.kind,
      clientInstanceId: signed.client.clientInstanceId,
      workstationId: signed.client.workstationId ?? null,
    }),
  });
  return response.status;
}

async function meStatus(baseUrl: string, accessToken: string): Promise<number> {
  return (await fetch(`${baseUrl}/api/v1/auth/me`, { headers: { authorization: `Bearer ${accessToken}` } })).status;
}

test('X-UIC-API-C-003 auth provider sign-in, refresh rotation and sign-out against IDN', async () => {
  // Desktop: the refresh token is persisted through the platform store and rotated on every refresh.
  const desktop = await signIn(node.url, 'desktop');
  expect(desktop.auth.session?.clientKind).toBe('desktop');
  expect(desktop.auth.session?.user?.id).toBeTruthy();
  const firstRefresh = desktop.savedRefreshToken();
  const firstAccess = await desktop.auth.getAccessToken();
  expect(firstRefresh).toBeTruthy();
  expect(firstAccess).toBeTruthy();

  expect(await desktop.auth.refresh()).toBe(true);
  const secondRefresh = desktop.savedRefreshToken();
  const secondAccess = await desktop.auth.getAccessToken();
  expect(secondRefresh).toBeTruthy();
  expect(secondRefresh).not.toBe(firstRefresh);
  expect(secondAccess).not.toBe(firstAccess);
  const me = (await desktop.api.request('GET', '/api/v1/auth/me')) as { session: { id: string } };
  expect(me.session.id).toBe(desktop.auth.session?.sessionId);

  await desktop.auth.signOut();
  expect(desktop.auth.session).toBeUndefined();
  expect(desktop.savedRefreshToken()).toBeUndefined();
  expect(await meStatus(node.url, secondAccess ?? '')).toBe(401);
  expect(await refreshStatus(node.url, desktop, secondRefresh ?? '')).toBe(401);
  expect(await refreshStatus(node.url, desktop, firstRefresh ?? '')).toBe(401);

  // Web: the refresh token is a cookie the page never sees; a refresh rotates it, the sign-out takes it back.
  const web = await signIn(node.url, 'web');
  expect(web.auth.session?.clientKind).toBe('web');
  const webAccess = await web.auth.getAccessToken();
  expect(await web.auth.refresh()).toBe(true);
  expect(await web.auth.getAccessToken()).not.toBe(webAccess);
  expect(web.cookies()).toContain('__Host-wp_rt');
  expect(web.savedRefreshToken()).toBeUndefined();
  expect(((await web.api.request('GET', '/api/v1/auth/me')) as { session: { id: string } }).session.id).toBe(
    web.auth.session?.sessionId,
  );
  await web.auth.signOut();
  expect(web.auth.session).toBeUndefined();
  expect(web.cookies()).toEqual([]);
});
