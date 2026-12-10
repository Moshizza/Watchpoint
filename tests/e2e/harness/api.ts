import { createApiWithAuth, type ApiClient, type AuthProvider } from '@watchpoint/api-client';
import { nodeUrl } from './node.ts';

export interface DeviceSummary {
  id: string;
  nativeId: string | null;
  type: { id: string; version: string };
  locationId: string | null;
}

export interface PropertyState {
  value: unknown;
  quality: string;
  sequence: number;
}

export interface DeviceState {
  id: string;
  overall: string;
  cause: unknown;
  health: { connectivity: string };
  properties: Record<string, PropertyState>;
  sequence: number;
}

export interface LocationSummary {
  id: string;
  parentId: string | null;
  name: { default: string };
  path: string;
}

export interface ConnectionSummary {
  id: string;
  name: { default: string };
  enabled: boolean;
  status: { state: string; reason: unknown };
}

/**
 * API-level checks through the generated TypeScript client (UIC §4), signed in as a desktop client so the
 * configuration endpoints are available (API §ConfigurationEndpoint).
 */
export class ApiDriver {
  readonly api: ApiClient;
  readonly auth: AuthProvider;

  private constructor(api: ApiClient, auth: AuthProvider) {
    this.api = api;
    this.auth = auth;
  }

  static async signIn(login: string, password: string, baseUrl = nodeUrl): Promise<ApiDriver> {
    let refreshToken: string | undefined;
    const { api, auth } = createApiWithAuth({
      baseUrl,
      language: () => 'en',
      store: {
        loadRefreshToken: () => Promise.resolve(refreshToken),
        saveRefreshToken: (token) => {
          refreshToken = token;
          return Promise.resolve();
        },
      },
      client: { kind: 'desktop', clientInstanceId: crypto.randomUUID(), appVersion: 'e2e', workstationId: 'e2e' },
    });
    const result = await auth.signIn(login, password);
    if (result.status !== 'signed') {
      throw new Error(`sign-in of ${login} answered ${result.status}`);
    }
    return new ApiDriver(api, auth);
  }

  /** Untyped JSON call (the harness reads fields the scenarios need, not whole DTOs). */
  async get<T>(path: string): Promise<T> {
    return (await this.api.request('GET', path)) as T;
  }

  async post<T>(path: string, body?: unknown): Promise<T> {
    return (await this.api.request('POST', path, { body })) as T;
  }

  async devices(): Promise<DeviceSummary[]> {
    const items: DeviceSummary[] = [];
    let cursor: string | null = null;
    do {
      const page: { items: DeviceSummary[]; nextCursor: string | null } = await this.get(
        `/api/v1/devices?limit=500${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ''}`,
      );
      items.push(...page.items);
      cursor = page.nextCursor;
    } while (cursor);
    return items;
  }

  async device(nativeId: string): Promise<DeviceSummary> {
    const found = (await this.devices()).find((d) => d.nativeId === nativeId);
    if (!found) {
      throw new Error(`device ${nativeId} not found`);
    }
    return found;
  }

  state(deviceId: string): Promise<DeviceState> {
    return this.get(`/api/v1/devices/${deviceId}/state`);
  }

  async states(deviceIds: readonly string[]): Promise<DeviceState[]> {
    const body: { items: DeviceState[] } = await this.post('/api/v1/states/batch', { ids: deviceIds });
    return body.items;
  }

  async locations(): Promise<LocationSummary[]> {
    return (await this.get<{ items: LocationSummary[] }>('/api/v1/locations')).items;
  }

  async location(path: string): Promise<LocationSummary> {
    const found = (await this.locations()).find((l) => l.path === path);
    if (!found) {
      throw new Error(`location ${path} not found`);
    }
    return found;
  }

  async connections(): Promise<ConnectionSummary[]> {
    return (await this.get<{ items: ConnectionSummary[] }>('/api/v1/connections')).items;
  }

  async connection(name: string): Promise<ConnectionSummary> {
    const found = (await this.connections()).find((c) => c.name.default === name);
    if (!found) {
      throw new Error(`connection ${name} not found`);
    }
    return found;
  }

  connectionAction(id: string, action: 'start' | 'stop' | 'restart'): Promise<unknown> {
    return this.post(`/api/v1/connections/${id}/${action}`);
  }

  async connectionState(name: string): Promise<string> {
    return (await this.connection(name)).status.state;
  }

  /**
   * Restarts a simulator connection and resolves when it is connected again: the embedded simulator builds a new
   * site, so its scenario timeline starts over (C-SIM §6.5). Returns the bounds of the timeline's time zero.
   */
  async restartSimulator(name: string): Promise<{ notBefore: number; notAfter: number }> {
    const connection = await this.connection(name);
    const notBefore = Date.now();
    await this.connectionAction(connection.id, 'restart');
    const deadline = notBefore + 30_000;
    // The restart passes through stopping/starting; wait for a fresh "connected" after it.
    let left = false;
    while (Date.now() < deadline) {
      const state = await this.connectionState(name);
      left ||= state !== 'connected';
      if (left && state === 'connected') {
        return { notBefore, notAfter: Date.now() };
      }
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
    throw new Error(`connection ${name} not connected again within 30 s`);
  }
}
