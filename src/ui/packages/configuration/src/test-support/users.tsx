import { json, page, problem, type Handler } from '@watchpoint/operation/testing';
import type {
  BeyondGiverItem,
  BeyondGiverKind,
  DriftRecord,
  GrantRecord,
  GroupRecord,
  PermissionRecord,
  SessionRecord,
  UserRecord,
} from '../users/usersApi.ts';
import { renderConfig, type ConfigOptions } from './fixtures.tsx';
import { devicesData, locationsData, tagsData } from './registry.tsx';

export function user(id: string, displayName: string, extra: Partial<UserRecord> = {}): UserRecord {
  return {
    id,
    login: displayName.toLowerCase().replace(/\s+/g, '.'),
    displayName,
    email: `${id}@example.test`,
    language: 'en',
    kind: 'person',
    enabled: true,
    administrator: false,
    mustChangePassword: false,
    lastSignInAt: '2026-12-18T08:00:00Z',
    version: 3,
    ...extra,
  };
}

/** `user-1` is the signed-in administrator of the harness. */
export const usersData: UserRecord[] = [
  user('user-1', 'Administrator', { administrator: true }),
  user('u2', 'Alice Martin'),
  user('u3', 'Bob Durand'),
  user('tpl', 'Operator template', { kind: 'template', lastSignInAt: null }),
];

export function permission(
  code: string,
  family: string,
  scopeKind: string,
  extra: Partial<PermissionRecord> = {},
): PermissionRecord {
  return {
    code,
    family,
    module: family,
    labelKey: `rights.permission.${code}.label`,
    descriptionKey: `rights.permission.${code}.description`,
    scopeKind,
    constraints: [],
    sensitive: false,
    ...extra,
  };
}

/** Real catalogue codes (their labels exist in en/fr/ar). */
export const permissionsData: PermissionRecord[] = [
  permission('operate.devices.view', 'operation.devices', 'Devices'),
  permission('alarms.acknowledge', 'operation.alarms', 'Devices', {
    constraints: ['RequireReason', 'MaxDuration', 'ClientKinds'],
  }),
  permission('config.registry.edit', 'configuration', 'Locations'),
  permission('config.rights.edit', 'configuration', 'None', { sensitive: true }),
  permission('admin.audit.view', 'administration', 'None'),
];

export function grant(id: string, permissionCode: string, extra: Partial<GrantRecord> = {}): GrantRecord {
  return {
    id,
    permission: permissionCode,
    scope: { everything: true },
    schedule: null,
    constraints: null,
    sourceJson: JSON.stringify({ kind: 'manual' }),
    createdAt: '2026-12-01T00:00:00Z',
    createdBy: 'user-1',
    ...extra,
  };
}

export const groupsData: GroupRecord[] = [
  { id: 'g1', name: 'Operators', description: 'Control room', members: ['u2', 'u3'], managers: ['u2'], version: 4 },
  { id: 'g2', name: 'Guards', description: null, members: [], managers: [], version: 1 },
];

export interface UsersOptions extends ConfigOptions {
  /** The catalogue of permissions, if not the usual one. */
  permissionsData?: PermissionRecord[];
  users?: UserRecord[];
  grants?: Record<string, GrantRecord[]>;
  groups?: GroupRecord[];
  drift?: DriftRecord[];
  /** The grants of `GET /users/beyond-giver`, by kind; two to a page. */
  beyondGiver?: Partial<Record<BeyondGiverKind, BeyondGiverItem[]>>;
  sessions?: SessionRecord[];
}

/** Renders the real configuration side with a fake users, groups and rights API (plus the registry's references). */
export async function renderUsers(options: UsersOptions = {}) {
  const users = [...(options.users ?? usersData)];
  let sessions = [...(options.sessions ?? [])];
  /** `If-Match` of the `PATCH /users/{id}` requests, in order. */
  const ifMatch: (string | null)[] = [];
  const grants: Record<string, GrantRecord[]> = { ...options.grants };
  /** The version of each user's grants, as `If-Match` must name it. */
  const versions: Record<string, number> = {};
  const groups = [...(options.groups ?? groupsData)];
  const routes: Record<string, Handler> = {
    'GET /api/v1/users': ({ url }) => {
      const text = (url.searchParams.get('text') ?? '').toLowerCase();
      return page(users.filter((u) => text === '' || u.displayName.toLowerCase().includes(text)));
    },
    // Before `/users/{id}`: routes match in order.
    'GET /api/v1/users/drift': ({ url }) => {
      const ids = (url.searchParams.get('ids') ?? '').split(',');
      return { items: (options.drift ?? []).filter((d) => ids.includes(d.user)) };
    },
    'GET /api/v1/users/beyond-giver': ({ url }) => {
      const lists = options.beyondGiver ?? {};
      const items = lists[(url.searchParams.get('kind') ?? 'beyondGiver') as BeyondGiverKind] ?? [];
      const start = Number(url.searchParams.get('cursor') ?? '0');
      const count = (kind: BeyondGiverKind) => lists[kind]?.length ?? 0;
      return {
        items: items.slice(start, start + 2),
        nextCursor: start + 2 < items.length ? String(start + 2) : null,
        totals: { beyondGiver: count('beyondGiver'), giverGone: count('giverGone'), service: count('service') },
      };
    },
    'POST /api/v1/users': ({ body }) => {
      const sent = body as Pick<UserRecord, 'login' | 'displayName' | 'kind'>;
      if (users.some((u) => u.login === sent.login)) {
        return problem(409, 'identity.user.login_taken', { args: { login: sent.login } });
      }
      const created = user('new-1', sent.displayName, sent);
      users.push(created);
      return created;
    },
    'PATCH /api/v1/users/{id}': ({ params, request, body }) => {
      ifMatch.push(request.headers.get('If-Match'));
      const index = users.findIndex((u) => u.id === params['id']);
      const current = users[index];
      if (current === undefined) {
        return problem(404, 'common.not_found');
      }
      const next = { ...current, ...(body as Partial<UserRecord>), version: current.version + 1 };
      users[index] = next;
      return next;
    },
    'POST /api/v1/users/{id}/password': () => new Response(null, { status: 204 }),
    'POST /api/v1/users/{id}/unlock': () => new Response(null, { status: 204 }),
    'POST /api/v1/users/{id}/mfa/reset': () => new Response(null, { status: 204 }),
    'GET /api/v1/users/{id}/lockout': () => ({ lockedUntil: null, recentFailures: 0, lockCount24h: 0 }),
    'GET /api/v1/sessions': ({ url }) => {
      const user = url.searchParams.get('user');
      return page(
        url.searchParams.get('all') === 'true' ? sessions : sessions.filter((x) => x.userId === (user ?? 'user-1')),
      );
    },
    'DELETE /api/v1/sessions/{id}': ({ params }) => {
      sessions = sessions.filter((x) => x.id !== params['id']);
      return new Response(null, { status: 204 });
    },
    'GET /api/v1/users/{id}': ({ params }) => {
      const found = users.find((u) => u.id === params['id']);
      return found ?? problem(404, 'common.not_found');
    },
    'GET /api/v1/users/{id}/grants': ({ params }) => ({
      grants: grants[params['id'] ?? ''] ?? [],
      version: versions[params['id'] ?? ''] ?? 0,
    }),
    'PUT /api/v1/users/{id}/grants': ({ params, request, body }) => {
      const version = versions[params['id'] ?? ''] ?? 0;
      if (request.headers.get('If-Match') !== `"${String(version)}"`) {
        return problem(412, 'common.version.conflict');
      }
      versions[params['id'] ?? ''] = version + 1;
      const sent = (body as { grants: GrantRecord[] }).grants.map((g, index) => ({
        ...g,
        id: g.id ?? `new-${String(index)}`,
      }));
      grants[params['id'] ?? ''] = sent;
      return { grants: sent, version: version + 1 };
    },
    'GET /api/v1/permissions': () => ({ items: options.permissionsData ?? permissionsData }),
    'GET /api/v1/user-groups': () => page(groups),
    'GET /api/v1/user-groups/{id}': ({ params }) =>
      groups.find((g) => g.id === params['id']) ?? problem(404, 'rights.group.not_found', { id: params['id'] }),
    'POST /api/v1/user-groups': ({ body }) => {
      const sent = body as Omit<GroupRecord, 'id' | 'version'>;
      const created: GroupRecord = {
        id: `g${String(groups.length + 1)}`,
        name: sent.name,
        description: sent.description ?? null,
        members: sent.members,
        managers: sent.managers,
        version: 1,
      };
      groups.push(created);
      return json(created, 201);
    },
    'PATCH /api/v1/user-groups/{id}': ({ params, body }) => {
      const index = groups.findIndex((g) => g.id === params['id']);
      const current = groups[index];
      if (current === undefined) {
        return problem(404, 'rights.group.not_found', { id: params['id'] });
      }
      const next = { ...current, ...(body as Partial<GroupRecord>), version: current.version + 1 };
      groups[index] = next;
      return next;
    },
    'GET /api/v1/locations': () => page(locationsData),
    'GET /api/v1/tags': () => page(tagsData),
    'GET /api/v1/tag-families': () => page([]),
    'GET /api/v1/servers': () =>
      page([{ id: 's1', displayName: 'NVR 1', vendorName: 'NVR', nativeId: 'nvr', locationId: 'campus' }]),
    'GET /api/v1/devices': () => page(devicesData),
    ...options.routes,
  };
  const harness = await renderConfig({
    registry: true,
    permissions: ['config.users.view', 'config.users.edit', 'config.rights.view', 'config.rights.edit'],
    ...options,
    routes,
  });
  return Object.assign(harness, { grants, versions, groups, users, ifMatch, sessions: () => sessions });
}
