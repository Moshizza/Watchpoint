import type { ApiClient } from '@watchpoint/api-client';
import { useOperation } from '@watchpoint/operation';
import { useMemo } from 'react';
import type { GrantRecord, Page } from './usersApi.ts';

/** What a copy carries (RGT `CopyWhat`, one flag per item). */
export const copyWhat = [
  'grants',
  'clientAccess',
  'workstations',
  'sessionPolicy',
  'groupMemberships',
  'notificationSubscriptions',
  'language',
  'mfaPolicy',
] as const;
export type CopyWhat = (typeof copyWhat)[number];

export const copyModes = ['replace', 'merge', 'remove'] as const;
export type CopyMode = (typeof copyModes)[number];

/** Kinds of scope references a copy can translate (RGT `ScopeEntityKind`). */
export type ScopeEntityKind = 'location' | 'server' | 'device' | 'tag';

export interface ScopeMapping {
  kind: ScopeEntityKind;
  from: string;
  to: string;
}

/** `POST /rights-copy/preview` body (RGT §10). */
export interface CopyRequest {
  source: string;
  targetUsers: string[];
  targetGroups: string[];
  what: CopyWhat[];
  mode: CopyMode;
  scopeTranslation: ScopeMapping[];
  skipAdministrators: boolean;
  skipDisabled: boolean;
}

export interface GrantDiff {
  /** `Added`, `Removed` or `Changed`. */
  kind: string;
  before: GrantRecord | null;
  after: GrantRecord | null;
}

export interface CopyFieldDiff {
  field: string;
  before: string | null;
  after: string | null;
}

export interface TargetPreview {
  user: string;
  displayName: string;
  /** `Included` or `Skipped`. */
  status: string;
  skipReason: string | null;
  grants: GrantDiff[];
  fields: CopyFieldDiff[];
  skippedGrants: { grant: GrantRecord; reasonCode: string }[];
}

export interface CopyPreview {
  previewId: string;
  targets: TargetPreview[];
  totalAdded: number;
  totalRemoved: number;
  totalChanged: number;
  warnings: { code: string; args: Record<string, unknown> }[];
}

/** `GET /rights-copy/operations` item (`OperationDto`). */
export interface CopyOperation {
  id: string;
  source: string;
  actor: string;
  at: string;
  configVersion: number;
  mode: string;
  reason: string | null;
  applied: TargetPreview[];
  undoneBy: string | null;
  undoOf: string | null;
  awaitingDraft: string | null;
  fieldFailures: { kind: string; id: string; code: string }[];
}

/** `GET /rights-copy/compare` (`ComparisonDto`). */
export interface UserComparison {
  a: string;
  b: string;
  families: {
    family: string;
    permissions: {
      permission: string;
      /** `OnlyInA`, `OnlyInB`, `Different` or `Identical`. */
      kind: string;
      a: GrantRecord[];
      b: GrantRecord[];
    }[];
  }[];
  fields: CopyFieldDiff[];
}

/** A preview is valid 15 minutes (RGT §10). */
export const previewLifetimeMs = 15 * 60_000;

const enc = encodeURIComponent;

export function rightsCopyApi(api: ApiClient) {
  return {
    preview: async (request: CopyRequest) =>
      (await api.send<CopyPreview>('POST', '/api/v1/rights-copy/preview', { body: request })).body,
    /** `200` applied, `202` waiting for approval in a draft (`awaitingDraft`). */
    apply: async (previewId: string, reason: string) => {
      const answer = await api.send<CopyOperation>('POST', '/api/v1/rights-copy/apply', {
        body: { previewId, reason },
      });
      return { operation: answer.body, awaitingApproval: answer.status === 202 };
    },
    history: async (cursor?: string) =>
      (
        await api.send<Page<CopyOperation>>(
          'GET',
          `/api/v1/rights-copy/operations?limit=100${cursor === undefined ? '' : `&cursor=${enc(cursor)}`}`,
        )
      ).body,
    undo: async (id: string) =>
      (await api.send<CopyOperation>('POST', `/api/v1/rights-copy/operations/${enc(id)}/undo`)).body,
    reapplyPreview: async (id: string) =>
      (await api.send<CopyPreview>('POST', `/api/v1/rights-copy/operations/${enc(id)}/reapply-preview`)).body,
    compare: async (a: string, b: string) =>
      (await api.send<UserComparison>('GET', `/api/v1/rights-copy/compare?a=${enc(a)}&b=${enc(b)}`)).body,
  };
}

export type RightsCopyApi = ReturnType<typeof rightsCopyApi>;

export function useRightsCopyApi(): RightsCopyApi {
  const { api } = useOperation();
  return useMemo(() => rightsCopyApi(api), [api]);
}

/** The scope references (locations, servers, devices, tags) the source's grants point at, each once. */
export function scopeReferences(grants: readonly GrantRecord[]): { kind: ScopeEntityKind; id: string }[] {
  const found = new Map<string, { kind: ScopeEntityKind; id: string }>();
  const add = (kind: ScopeEntityKind, ids: readonly string[] | null | undefined) => {
    for (const id of ids ?? []) {
      found.set(`${kind}:${id}`, { kind, id });
    }
  };
  for (const grant of grants) {
    if (grant.scope.everything) {
      continue;
    }
    add('location', grant.scope.locations);
    add('location', grant.scope.sites);
    add('server', grant.scope.servers);
    add('device', grant.scope.devices);
    add('tag', grant.scope.tagsAny);
    add('tag', grant.scope.tagsExclude);
  }
  return [...found.values()];
}
