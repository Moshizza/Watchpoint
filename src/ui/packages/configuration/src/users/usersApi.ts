import type { ApiClient } from '@watchpoint/api-client';
import { useOperation } from '@watchpoint/operation';
import { useMemo } from 'react';
import type { ConfigObjectType } from '../shared/objectTypes.ts';

/**
 * `GET /users` item (IDN §7.2 user JSON, the `User` record without secrets). Fields beyond the identity are optional:
 * a server that does not send them yet leaves the grid cells empty.
 */
export interface UserRecord {
  id: string;
  login: string;
  displayName: string;
  email: string | null;
  phone?: string | null;
  language: string;
  timeZone?: string | null;
  /** `person`, `template`, `script`, `federation` or `breakGlass`. */
  kind: string;
  enabled: boolean;
  administrator: boolean;
  mustChangePassword: boolean;
  lastSignInAt: string | null;
  validFrom?: string | null;
  validUntil?: string | null;
  /** `local`, `directory`, `oidc` or `none`. */
  authSource?: string;
  externalProvider?: string | null;
  /** Client kinds allowed (`desktop`, `web`, `mobile`, `api`); empty means all. */
  allowedClients?: string[];
  /** Workstations allowed (ids or names); empty means all. */
  allowedWorkstations?: string[];
  sessionPolicy?: SessionPolicy | null;
  /** MFA policy: `inherit`, `required` or `notRequired`. */
  mfa?: string;
  mfaEnrolled?: boolean | null;
  version: number;
}

/** IDN `SessionPolicy` (0 concurrent sessions means no limit). */
export interface SessionPolicy {
  maxConcurrentSessions: number;
  idleLockMinutes: number;
  maxSessionLengthMinutes: number;
}

/** Fields a `PATCH /users/{id}` changes (IDN `UserUpdate`: absent fields keep their value). */
export type UserPatch = Partial<
  Pick<
    UserRecord,
    | 'displayName'
    | 'email'
    | 'phone'
    | 'language'
    | 'timeZone'
    | 'enabled'
    | 'validFrom'
    | 'validUntil'
    | 'allowedClients'
    | 'allowedWorkstations'
    | 'mfa'
  > & { sessionPolicy: SessionPolicy }
>;

/** Directory and OIDC users: identity fields come from the directory and are read-only (UIF §10). */
export const isExternal = (user: Pick<UserRecord, 'authSource'>): boolean =>
  user.authSource === 'directory' || user.authSource === 'oidc';

/** Validity state of a user at `now`: not yet valid, valid or expired (UIF §10 validity column). */
export function validityState(
  user: Pick<UserRecord, 'validFrom' | 'validUntil'>,
  now: Date,
): 'pending' | 'valid' | 'expired' {
  if (user.validFrom !== undefined && user.validFrom !== null && new Date(user.validFrom) > now) {
    return 'pending';
  }
  if (user.validUntil !== undefined && user.validUntil !== null && new Date(user.validUntil) <= now) {
    return 'expired';
  }
  return 'valid';
}

/** `GET /sessions` item (`SessionDto`, IDN §7.2). */
export interface SessionRecord {
  id: string;
  userId: string;
  clientKind: string;
  clientInstanceId: string;
  workstationId: string | null;
  /** The enrolled name of a verified workstation, else what the client called it. */
  workstationName?: string | null;
  workstationVerified?: boolean;
  remoteIp: string | null;
  createdAt: string;
  lastActivityAt: string;
  expiresAt: string;
  /** `operation` or `configuration` (MNT §5.1); absent from servers that do not send it. */
  side?: string;
}

/** `GET /users/{id}/lockout` (`LockoutStatus`). */
export interface LockoutRecord {
  lockedUntil: string | null;
  recentFailures: number;
  lockCount24h: number;
}

export const isTemplate = (user: Pick<UserRecord, 'kind'>): boolean => user.kind === 'template';

/** What automations act as (AUT §5): never signs in. */
export const isScript = (user: Pick<UserRecord, 'kind'>): boolean => user.kind === 'script';

/** U8 (IDN §3): an administrator or the break-glass account is changed only by an administrator. */
export const isProtectedAccount = (user: Pick<UserRecord, 'administrator' | 'kind'>): boolean =>
  user.administrator || user.kind === 'breakGlass';

/** Whether the signed-in user is an administrator (the sign-in answer's `user.administrator`). */
export function useIsAdministrator(): boolean {
  const { auth } = useOperation();
  return auth.session?.user?.['administrator'] === true;
}

/** `GET /user-groups` item (RGT §8, `GroupDto`). */
export interface GroupRecord {
  id: string;
  name: string;
  description: string | null;
  members: string[];
  managers: string[];
  version: number;
}

/** `GET /permissions` item (RGT catalogue, `PermissionDto`). */
export interface PermissionRecord {
  code: string;
  family: string;
  module: string;
  labelKey: string;
  descriptionKey: string;
  /** `None`, `Devices`, `Locations` or `System`. */
  scopeKind: string;
  /** `RequireReason`, `RequireFourEyes`, `RequireStepUp`, `MaxDuration`, `PriorityRange`, `ClientKinds`, `MaxLookback`, `PtzPriority`. */
  constraints: string[];
  sensitive: boolean;
}

/** RGT `GrantScope` as JSON (`ScopeDto`). */
export interface GrantScope {
  everything: boolean;
  locations?: string[] | null;
  servers?: string[] | null;
  categories?: string[] | null;
  types?: string[] | null;
  tagsAny?: string[] | null;
  tagsExclude?: string[] | null;
  devices?: string[] | null;
  sites?: string[] | null;
}

/** RGT `GrantConstraints` as JSON (`ConstraintsDto`). */
export interface GrantConstraints {
  requireReason?: boolean;
  requireFourEyes?: boolean;
  requireStepUp?: boolean;
  maxDurationSeconds?: number | null;
  priorityMin?: number | null;
  priorityMax?: number | null;
  clientKinds?: string[] | null;
  maxLookbackSeconds?: number | null;
  /** 1 to 10; 5 without one (VID §7). */
  ptzPriority?: number | null;
}

/** One grant (`GrantDto`): `sourceJson` is the RGT `GrantSource` as a JSON string. */
export interface GrantRecord {
  id: string | null;
  permission: string;
  scope: GrantScope;
  schedule: string | null;
  constraints: GrantConstraints | null;
  sourceJson: string | null;
  createdAt?: string | null;
  createdBy?: string | null;
}

/** Where a grant comes from (RGT `GrantSource`). */
export type GrantSource =
  | { kind: 'manual' }
  | { kind: 'copiedFrom'; sourceUser: string; operationId: string; at: string; sourceWasTemplate: boolean }
  | { kind: 'directoryMapping'; providerId: string; groupDn: string; templateUser: string };

export function grantSource(grant: Pick<GrantRecord, 'sourceJson'>): GrantSource {
  if (grant.sourceJson === null || grant.sourceJson === '') {
    return { kind: 'manual' };
  }
  try {
    const raw = JSON.parse(grant.sourceJson) as Record<string, unknown>;
    const kind = typeof raw['kind'] === 'string' ? raw['kind'] : typeof raw['Kind'] === 'string' ? raw['Kind'] : '';
    const pick = (name: string) => {
      const value = raw[name] ?? raw[name.charAt(0).toUpperCase() + name.slice(1)];
      return typeof value === 'string' ? value : '';
    };
    if (kind === 'copiedFrom') {
      return {
        kind,
        sourceUser: pick('sourceUser'),
        operationId: pick('operationId'),
        at: pick('at'),
        sourceWasTemplate: raw['sourceWasTemplate'] === true || raw['SourceWasTemplate'] === true,
      };
    }
    if (kind === 'directoryMapping') {
      return { kind, providerId: pick('providerId'), groupDn: pick('groupDn'), templateUser: pick('templateUser') };
    }
  } catch {
    // An unreadable source shows as manual.
  }
  return { kind: 'manual' };
}

/** `GET /users/{id}/effective` (RGT §12): the decision, its constraints and why each grant matched or not. */
export interface EffectiveRights {
  allowed: boolean;
  constraints: GrantConstraints | null;
  denialCode: string | null;
  explanation: { grant: GrantRecord; matched: boolean; reason: string }[];
}

/** `GET /users/drift` item (RGT §9). */
export interface DriftRecord {
  user: string;
  /** `NotFromTemplate`, `InSync`, `TemplateChanged`, `ModifiedManually` or `TemplateChangedAndModified`. */
  status: string;
  template: string | null;
  lastOperation: string | null;
  manualAdditions: number;
  missingFromTemplate: number;
  changedFromTemplate: number;
}

/** The lists of `GET /users/beyond-giver` (RGT §10.1). */
export const beyondGiverKinds = ['beyondGiver', 'giverGone', 'service'] as const;
export type BeyondGiverKind = (typeof beyondGiverKinds)[number];

/** A grant its giver could not give now, whose giver is gone, or that the service gave (RGT §10.1). */
export interface BeyondGiverItem {
  user: string;
  giver: string | null;
  /** Why the giver could not give it now; only for `beyondGiver`. */
  reason: string | null;
  grant: GrantRecord;
}

/** Group bulk actions (`GroupBulkAction`, RGT §8). */
export type GroupBulkAction = 'disable' | 'extendValidity' | 'signOut' | 'forcePasswordChange' | 'resetMfa';

export interface Page<T> {
  items: T[];
  nextCursor: string | null;
}

/** CFG type of a user's grants (RGT `rights.grants`). */
export const grantsType = 'rights.grants';

const enc = encodeURIComponent;

/** Users, groups and rights endpoints (IDN §7.2, RGT §12). */
export function usersApi(api: ApiClient) {
  const get = async <T>(path: string): Promise<T> => (await api.send<T>('GET', path)).body;
  return {
    users: (text = '', paging: { limit?: number; cursor?: string } = {}) => {
      const params = new URLSearchParams();
      if (text !== '') {
        params.set('text', text);
      }
      params.set('limit', String(paging.limit ?? 500));
      if (paging.cursor !== undefined) {
        params.set('cursor', paging.cursor);
      }
      return get<Page<UserRecord>>(`/api/v1/users?${params.toString()}`);
    },
    /** Every user (paging through `GET /users`), at most `limit`. */
    allUsers: async (limit = 10_000): Promise<UserRecord[]> => {
      const found: UserRecord[] = [];
      let cursor: string | null = null;
      do {
        const params = new URLSearchParams({ limit: '1000' });
        if (cursor !== null) {
          params.set('cursor', cursor);
        }
        const answer: Page<UserRecord> = await get<Page<UserRecord>>(`/api/v1/users?${params.toString()}`);
        found.push(...answer.items);
        cursor = answer.nextCursor;
      } while (cursor !== null && found.length < limit);
      return found.slice(0, limit);
    },
    user: (id: string) => get<UserRecord>(`/api/v1/users/${enc(id)}`),
    groups: async () => (await get<Page<GroupRecord>>('/api/v1/user-groups')).items,
    group: (id: string) => get<GroupRecord>(`/api/v1/user-groups/${enc(id)}`),
    createGroup: async (body: { name: string; description?: string; members: string[]; managers: string[] }) =>
      (await api.send<GroupRecord>('POST', '/api/v1/user-groups', { body })).body,
    updateGroup: async (
      id: string,
      body: { name?: string; description?: string; members?: string[]; managers?: string[] },
      version: number,
    ) =>
      (
        await api.send<GroupRecord>('PATCH', `/api/v1/user-groups/${enc(id)}`, {
          body,
          headers: { 'If-Match': `"${String(version)}"` },
        })
      ).body,
    deleteGroup: async (id: string) => {
      await api.send('DELETE', `/api/v1/user-groups/${enc(id)}`);
    },
    groupBulk: async (id: string, action: GroupBulkAction, validUntil?: string) =>
      (
        await api.send<{ failed: string[] }>('POST', `/api/v1/user-groups/${enc(id)}/bulk`, {
          body: { action, ...(validUntil === undefined ? {} : { validUntil }) },
        })
      ).body,
    permissions: async () => (await get<{ items: PermissionRecord[] }>('/api/v1/permissions')).items,
    grants: async (userId: string) =>
      (await get<{ grants: GrantRecord[] }>(`/api/v1/users/${enc(userId)}/grants`)).grants,
    effective: (userId: string, permission: string, device?: string) =>
      get<EffectiveRights>(
        `/api/v1/users/${enc(userId)}/effective?permission=${enc(permission)}${device === undefined || device === '' ? '' : `&device=${enc(device)}`}`,
      ),
    /** A user that automations act as: it never signs in, so no password. */
    createScriptUser: async (body: { login: string; displayName: string }) =>
      (await api.send<UserRecord>('POST', '/api/v1/users', { body: { ...body, kind: 'script', authSource: 'none' } }))
        .body,
    updateUser: async (user: Pick<UserRecord, 'id' | 'version'>, patch: UserPatch) =>
      (
        await api.send<UserRecord>('PATCH', `/api/v1/users/${enc(user.id)}`, {
          body: patch,
          headers: { 'If-Match': `"${String(user.version)}"` },
        })
      ).body,
    resetPassword: async (id: string, body: { password: string; mustChange: boolean }) => {
      await api.send('POST', `/api/v1/users/${enc(id)}/password`, { body });
    },
    unlock: async (id: string) => {
      await api.send('POST', `/api/v1/users/${enc(id)}/unlock`);
    },
    resetMfa: async (id: string) => {
      await api.send('POST', `/api/v1/users/${enc(id)}/mfa/reset`);
    },
    lockout: (id: string) => get<LockoutRecord>(`/api/v1/users/${enc(id)}/lockout`),
    /** A user's active sessions (`?user=`), or the caller's. */
    sessions: async (user?: string) =>
      (await get<Page<SessionRecord>>(`/api/v1/sessions${user === undefined ? '' : `?user=${enc(user)}`}`)).items,
    /** Every user's active sessions (`GET /sessions?all=true`, `admin.sessions.view`). */
    allSessions: async () => (await get<Page<SessionRecord>>('/api/v1/sessions?all=true')).items,
    revokeSession: async (id: string, reason?: string) => {
      await api.send('DELETE', `/api/v1/sessions/${enc(id)}${reason === undefined ? '' : `?reason=${enc(reason)}`}`);
    },
    drift: async (ids: readonly string[]) =>
      ids.length === 0
        ? []
        : (await get<{ items: DriftRecord[] }>(`/api/v1/users/drift?ids=${ids.map(enc).join(',')}`)).items,
    /** One page of the grants of a kind, with the numbers of every kind (`config.rights.view`). */
    beyondGiver: (kind: BeyondGiverKind, cursor: string) =>
      get<Page<BeyondGiverItem> & { totals: Record<BeyondGiverKind, number> }>(
        `/api/v1/users/beyond-giver?kind=${kind}&limit=100${cursor === '' ? '' : `&cursor=${enc(cursor)}`}`,
      ),
  };
}

export type UsersApi = ReturnType<typeof usersApi>;

/** The users API over the shell's client. */
export function useUsersApi(): UsersApi {
  const { api } = useOperation();
  return useMemo(() => usersApi(api), [api]);
}

/**
 * A user's grants as a configurable object (RGT `rights.grants`): read with `GET /users/{id}/grants`, quick edit as a
 * full replacement with `PUT` and `If-Match`: what somebody else changed meanwhile is not overwritten.
 */
export const grantsObjectType: ConfigObjectType = {
  type: grantsType,
  labelKey: 'config.users.rights.title',
  route: (id) => `/config/users/${id}?tab=rights`,
  read: async (api, id) => {
    const { grants, version } = (
      await api.send<{ grants: GrantRecord[]; version: number }>('GET', `/api/v1/users/${enc(id)}/grants`)
    ).body;
    return { content: { grants }, version };
  },
  quickEdit: (api, id, content, version) =>
    api.send('PUT', `/api/v1/users/${enc(id)}/grants`, {
      body: content,
      headers: { 'If-Match': `"${String(version)}"` },
    }),
};
