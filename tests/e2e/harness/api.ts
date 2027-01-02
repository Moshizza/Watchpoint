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
  serverUnavailable: boolean;
  health: { connectivity: string };
  properties: Record<string, PropertyState>;
  sequence: number;
}

export interface JournalEvent {
  id: string;
  sequence: number;
  kind: string;
  sourceTime: string | null;
  receivedTime: string;
  source: { entityId: string } | null;
}

/** An open alarm (`AlarmDto`, ALM §8) as `GET /alarms` and the details return it. */
export interface Alarm {
  id: string;
  ruleKey: string;
  device: string | null;
  state: 'active' | 'acknowledged' | 'activeResolved' | 'resolved' | 'shelved' | 'closed';
  priority: number;
  band: string;
  raisedAt: string;
  count: number;
  conditionActive: boolean;
  acknowledgedAt: string | null;
  acknowledgedBy: string | null;
  ownerUser: string | null;
  escalationLevel: number;
  louderSound: boolean;
}

/** One entry of an alarm's timeline (`GET /alarms/{id}`, HIS records). */
export interface AlarmTimelineEntry {
  time: string;
  kind: string;
  actorUser: string | null;
  body: Record<string, unknown> | null;
}

/** A command with its lifecycle (`GET /commands/{id}`, CMD §11). */
export interface Command {
  id: string;
  deviceId: string;
  command: string;
  state: string;
  issuer: { userId: string | null; clientKind: string | null };
  requestedAt: string;
  queuedAt: string | null;
  dispatchedAt: string | null;
  completedAt: string | null;
  verifiedAt: string | null;
  expiresAt: string | null;
  failure: { code?: string; message?: string; [key: string]: unknown } | null;
}

export interface UserSummary {
  id: string;
  login: string;
  displayName: string;
  administrator: boolean;
}

/** A grant as `PUT /users/{id}/grants` takes it (RGT §5). */
export interface Grant {
  permission: string;
  scope: { everything: boolean; locations?: string[] };
  constraints?: { requireReason?: boolean; requireStepUp?: boolean; requireFourEyes?: boolean; ptzPriority?: number };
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
  status: { state: string; reason: unknown; lastConnectedAt: string | null };
}

export type ClientKind = 'desktop' | 'web' | 'mobile';

/** As the API has it: a scenario sends it back with a change. */
export type AlarmRule = { id: string; key: string; version: number; display: Record<string, unknown> } & Record<
  string,
  unknown
>;

/**
 * API-level checks through the generated TypeScript client (UIC §4), signed in as a desktop client so the
 * configuration endpoints are available (API §ConfigurationEndpoint).
 */
export class ApiDriver {
  readonly api: ApiClient;
  readonly auth: AuthProvider;
  private readonly baseUrl: string;

  private constructor(api: ApiClient, auth: AuthProvider, baseUrl: string) {
    this.api = api;
    this.auth = auth;
    this.baseUrl = baseUrl;
  }

  /** Signs in; `code` answers when a second factor is asked for (IDN §10). */
  static async signIn(
    login: string,
    password: string,
    baseUrl = nodeUrl,
    kind: ClientKind = 'desktop',
    code?: () => Promise<string>,
  ): Promise<ApiDriver> {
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
      client: { kind, clientInstanceId: crypto.randomUUID(), appVersion: 'e2e', workstationId: 'e2e' },
    });
    // A sign-in can fail with an internal error while the user directory is read synchronously (#272): retry.
    let result: Awaited<ReturnType<typeof auth.signIn>>;
    for (let attempt = 1; ; attempt++) {
      try {
        result = await auth.signIn(login, password);
        break;
      } catch (error) {
        if (attempt >= 5 || (error as { status?: number }).status !== 500) {
          throw error;
        }
        await new Promise((resolve) => setTimeout(resolve, 200));
      }
    }
    if (result.status === 'mfa' && code !== undefined) {
      result = await auth.verifyMfa(result.mfaToken, 'totp', await code());
    }
    if (result.status !== 'signed') {
      throw new Error(`sign-in of ${login} answered ${result.status}`);
    }
    return new ApiDriver(api, auth, baseUrl);
  }

  /** Untyped JSON call (the harness reads fields the scenarios need, not whole DTOs). */
  /** What the audit has of an action in the last hour, newest first. */
  async audit<T>(action: string): Promise<T[]> {
    const [from, to] = [-3_600_000, 60_000].map((offset) => new Date(Date.now() + offset).toISOString());
    return (await this.get<{ items: T[] }>(`/api/v1/audit?${new URLSearchParams({ action, from: from!, to: to! })}`))
      .items;
  }

  async get<T>(path: string): Promise<T> {
    return (await this.api.request('GET', path)) as T;
  }

  async post<T>(path: string, body?: unknown): Promise<T> {
    return (await this.api.request('POST', path, { body })) as T;
  }

  async put<T>(path: string, body?: unknown): Promise<T> {
    return (await this.api.request('PUT', path, { body })) as T;
  }

  /** A request with headers (ETag / If-Match), through the same token as the client. */
  async raw(method: string, path: string, init: { body?: unknown; headers?: Record<string, string> } = {}) {
    const token = await this.auth.getAccessToken();
    const response = await fetch(`${this.baseUrl}${path}`, {
      method,
      headers: {
        accept: 'application/json',
        ...(token ? { authorization: `Bearer ${token}` } : {}),
        ...(init.body === undefined ? {} : { 'content-type': 'application/json' }),
        ...init.headers,
      },
      ...(init.body === undefined ? {} : { body: JSON.stringify(init.body) }),
    });
    if (!response.ok) {
      throw new Error(`${method} ${path}: ${response.status} ${await response.text()}`);
    }
    return response;
  }

  /**
   * Versioned PATCH (API §.Versioned): `If-Match` from the ETag, or from the resource's `version` where the GET
   * writes no ETag (connections, at the time of T1.25).
   */
  async patch(path: string, body: unknown): Promise<void> {
    const response = await this.raw('GET', path);
    const version = ((await response.json()) as { version?: number }).version;
    const etag = response.headers.get('etag') ?? (version === undefined ? null : `"${version}"`);
    if (!etag) {
      throw new Error(`no ETag nor version on ${path}`);
    }
    await this.raw('PATCH', path, { body, headers: { 'if-match': etag } });
  }

  /**
   * Publishes changes through a draft of their own (CFG §5), for what has no page yet or is not what the scenario is
   * about. Resolves with what the draft's check said: warnings do not hold a publish.
   */
  async publish(
    name: string,
    entries: readonly { ref: { type: string; id: string }; operation: string; content?: unknown }[],
  ): Promise<{ code: string; args: Record<string, unknown> }[]> {
    const created = await this.raw('POST', '/api/v1/drafts', { body: { name } });
    const { id } = (await created.json()) as { id: string };
    let etag = created.headers.get('etag') ?? '';
    for (const entry of entries) {
      // A change names the version it is made on, as the editor does.
      const { liveVersion } = await this.get<{ liveVersion: number | null }>(
        `/api/v1/drafts/${id}/objects/${entry.ref.type}/${entry.ref.id}`,
      );
      const body = { ...entry, baseVersion: liveVersion };
      const stored = await this.raw('PUT', `/api/v1/drafts/${id}/entries`, { body, headers: { 'if-match': etag } });
      etag = stored.headers.get('etag') ?? '';
    }
    const { problems } = (await (await this.raw('POST', `/api/v1/drafts/${id}/validate`)).json()) as {
      problems: { code: string; args: Record<string, unknown> }[];
    };
    await this.raw('POST', `/api/v1/drafts/${id}/publish`, { body: { comment: name }, headers: { 'if-match': etag } });
    return problems;
  }

  /** Event journal entries of one entity in a time window (EVT), oldest first. */
  async events(entityId: string, from: Date, to: Date): Promise<JournalEvent[]> {
    const items: JournalEvent[] = [];
    let cursor: string | null = null;
    do {
      const query = new URLSearchParams({
        from: from.toISOString(),
        to: to.toISOString(),
        entity: entityId,
        limit: '500',
      });
      if (cursor) {
        query.set('cursor', cursor);
      }
      const page: { items: JournalEvent[]; nextCursor: string | null } = await this.get(`/api/v1/events?${query}`);
      items.push(...page.items);
      cursor = page.nextCursor;
    } while (cursor);
    return items.sort((a, b) => a.sequence - b.sequence);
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

  /**
   * A device by native id, waiting up to `timeoutMs` for it: a connection reports `connected` before its
   * auto-import has created the devices. With `locationId`, only devices of that location (two simulator
   * connections at different locations import the same native ids).
   */
  async device(nativeId: string, timeoutMs = 30_000, locationId?: string): Promise<DeviceSummary> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const found = (await this.devices()).find(
        (d) => d.nativeId === nativeId && (locationId === undefined || d.locationId === locationId),
      );
      if (found) {
        return found;
      }
      if (Date.now() >= deadline) {
        throw new Error(`device ${nativeId} not found within ${timeoutMs / 1000} s`);
      }
      await new Promise((resolve) => setTimeout(resolve, 250));
    }
  }

  /** A standard alarm rule by its key, waiting for it: the connection reports `connected` before they are there. */
  async alarmRule(key: string, timeoutMs = 30_000): Promise<AlarmRule> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const found = (await this.get<AlarmRule[]>('/api/v1/alarm-rules')).find((rule) => rule.key === key);
      if (found) {
        return found;
      }
      if (Date.now() >= deadline) {
        throw new Error(`alarm rule ${key} not found within ${timeoutMs / 1000} s`);
      }
      await new Promise((resolve) => setTimeout(resolve, 250));
    }
  }

  state(deviceId: string): Promise<DeviceState> {
    return this.get(`/api/v1/devices/${deviceId}/state`);
  }

  /**
   * One property's current value, unwrapped from the typed form the API uses for non-JSON kinds
   * (`{ k: "enum" | "dec" | "dur" …, v }`): decimals as numbers, the rest as their text.
   */
  async property(deviceId: string, path: string): Promise<unknown> {
    const value = (await this.state(deviceId)).properties[path]?.value;
    if (value !== null && typeof value === 'object' && 'k' in value && 'v' in value) {
      const typed = value as { k: string; v: unknown };
      return typed.k === 'dec' ? Number(typed.v) : typed.v;
    }
    return value;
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

  async locationNamed(name: string): Promise<LocationSummary> {
    const found = (await this.locations()).find((l) => l.name.default === name);
    if (!found) {
      throw new Error(`location ${name} not found`);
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
    // The restart can be over before the first look: wait for a new connect, not for the states on the way.
    while (Date.now() < deadline) {
      const { state, lastConnectedAt } = (await this.connection(name)).status;
      if (state === 'connected' && lastConnectedAt !== connection.status.lastConnectedAt) {
        return { notBefore, notAfter: Date.now() };
      }
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
    throw new Error(`connection ${name} not connected again within 30 s`);
  }

  /** Open alarms (`GET /alarms`) visible to the caller, optionally of one device. */
  async alarms(deviceId?: string): Promise<Alarm[]> {
    const items = await this.get<Alarm[]>('/api/v1/alarms');
    return deviceId === undefined ? items : items.filter((alarm) => alarm.device === deviceId);
  }

  /** One alarm with its timeline (ALM §8; kept after the alarm closed). */
  alarm(id: string): Promise<{ alarm: Alarm; timeline: AlarmTimelineEntry[] }> {
    return this.get(`/api/v1/alarms/${id}`);
  }

  acknowledge(id: string): Promise<unknown> {
    return this.post(`/api/v1/alarms/${id}/acknowledge`, {});
  }

  comment(id: string, text: string): Promise<unknown> {
    return this.post(`/api/v1/alarms/${id}/comment`, { text });
  }

  /** Requests a command on one device (CMD §11); resolves with the accepted command id. */
  async requestCommand(
    deviceId: string,
    command: string,
    args: Record<string, unknown> = {},
    options: { reason?: string } = {},
  ): Promise<string> {
    const accepted: { id: string } = await this.post('/api/v1/commands', {
      target: { deviceId },
      command,
      arguments: args,
      clientCommandId: crypto.randomUUID(),
      ...options,
    });
    return accepted.id;
  }

  command(id: string): Promise<Command> {
    return this.get(`/api/v1/commands/${id}`);
  }

  /** Waits for a command to reach one of `states` and returns it. */
  async commandIn(id: string, states: readonly string[], timeoutMs = 15_000): Promise<Command> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const command = await this.command(id);
      if (states.includes(command.state)) {
        return command;
      }
      if (Date.now() >= deadline) {
        throw new Error(`command ${id} is ${command.state}, not ${states.join('|')}, after ${timeoutMs / 1000} s`);
      }
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
  }

  async user(login: string): Promise<UserSummary> {
    const found = (await this.get<{ items: UserSummary[] }>('/api/v1/users')).items.find((u) => u.login === login);
    if (!found) {
      throw new Error(`user ${login} not found`);
    }
    return found;
  }

  /** Replaces a user's grants (RGT §5) with the given permissions on the whole site. */
  async grant(login: string, permissions: readonly string[]): Promise<void> {
    await this.setGrants(
      login,
      permissions.map((permission) => ({ permission, scope: { everything: true } })),
    );
  }

  /** Replaces a user's grants (RGT §5). */
  async setGrants(login: string, grants: readonly Grant[]): Promise<void> {
    const user = await this.user(login);
    const path = `/api/v1/users/${user.id}/grants`;
    const { version } = await this.get<{ version: number }>(path);
    await this.raw('PUT', path, {
      body: { grants },
      headers: { 'if-match': `"${version}"` },
    });
  }

  /**
   * Changes settings of a simulator connection (merged over the current ones, IRT §7.1) and resolves when it is
   * connected again on them: the new site's scenario timeline starts at the returned bounds (C-SIM §6.5).
   */
  async setSimulatorSettings(
    name: string,
    settings: Record<string, unknown>,
  ): Promise<{ notBefore: number; notAfter: number }> {
    const connection = await this.connection(name);
    const current: { settings: Record<string, unknown> } = await this.get(`/api/v1/connections/${connection.id}`);
    await this.patch(`/api/v1/connections/${connection.id}`, { settings: { ...current.settings, ...settings } });
    return this.restartSimulator(name);
  }

  /**
   * Nothing happens at the site any more: the timeline of the seed (m2-site forces a door after 20 s) waits until the returned
   * function plays it from its start. For a scenario that gets ready first, and how long that takes depends on the machine.
   */
  async quietSimulator(name: string): Promise<() => Promise<{ notBefore: number; notAfter: number }>> {
    const { id } = await this.connection(name);
    const { scenario } = (await this.get<{ settings: Record<string, unknown> }>(`/api/v1/connections/${id}`)).settings;
    // One step that is a day away: without any, the simulator makes things up by itself (C-SIM §6.5).
    const steps = [{ at: 'PT24H', device: 'door-0001', set: { 'doorPosition.position': 'closed' } }];
    await this.setSimulatorSettings(name, { scenario: JSON.stringify({ loop: false, steps }) });
    return () => this.setSimulatorSettings(name, { scenario });
  }
}
