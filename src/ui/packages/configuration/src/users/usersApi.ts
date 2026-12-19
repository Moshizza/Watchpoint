import type { ApiClient } from '@watchpoint/api-client';
import { useOperation } from '@watchpoint/operation';
import { useMemo } from 'react';
import type { ConfigObjectType } from '../shared/objectTypes.ts';

/** `GET /users` item (IDN §7.2 user JSON). Fields beyond the identity are optional: older servers omit them. */
export interface UserRecord {
  id: string;
  login: string;
  displayName: string;
  email: string | null;
  phone?: string | null;
  language: string;
  timeZone?: string | null;
  /** `person` or `template`. */
  kind: string;
  enabled: boolean;
  administrator: boolean;
  mustChangePassword: boolean;
  lastSignInAt: string | null;
  validFrom?: string | null;
  validUntil?: string | null;
  /** `local`, `ldap` or `oidc`. */
  authSource?: string;
  externalProvider?: string | null;
  allowedClients?: string[];
  allowedWorkstations?: string[];
  sessionPolicy?: SessionPolicy | null;
  /** MFA policy: `inherit`, `required`, `exempt`. */
  mfa?: string;
  mfaEnrolled?: boolean;
  version: number;
}

/** IDN `SessionPolicy`. */
export interface SessionPolicy {
  idleTimeoutMinutes?: number | null;
  maxSessions?: number | null;
  [key: string]: unknown;
}

export const isTemplate = (user: Pick<UserRecord, 'kind'>): boolean => user.kind === 'template';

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
  /** `RequireReason`, `RequireFourEyes`, `RequireStepUp`, `MaxDuration`, `PriorityRange`, `ClientKinds`, `MaxLookback`. */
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

/** Group bulk actions (`GroupBulkAction`, RGT §8). */
export type GroupBulkAction = 'disable' | 'extendValidity' | 'signOut' | 'forcePasswordChange';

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
    drift: async (ids: readonly string[]) =>
      ids.length === 0
        ? []
        : (await get<{ items: DriftRecord[] }>(`/api/v1/users/drift?ids=${ids.map(enc).join(',')}`)).items,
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
 * full replacement with `PUT` (the grants carry no version: the server checks escalation and validity).
 */
export const grantsObjectType: ConfigObjectType = {
  type: grantsType,
  labelKey: 'config.users.rights.title',
  route: (id) => `/config/users/${id}?tab=rights`,
  read: async (api, id) => ({
    content: {
      grants: (await api.send<{ grants: GrantRecord[] }>('GET', `/api/v1/users/${enc(id)}/grants`)).body.grants,
    },
    version: 0,
  }),
  quickEdit: (api, id, content) => api.send('PUT', `/api/v1/users/${enc(id)}/grants`, { body: content }),
};
