import { useApiQuery } from '@watchpoint/api-client/react';
import { useMemo } from 'react';

/** Permission codes the operation screens gate on (the server's own constants, EVT §10 and CMD §9). */
export const operationPermissions = {
  commandsViewAll: 'commands.viewAll',
  eventsView: 'operate.events.view',
  eventsExport: 'operate.events.export',
  notesCreate: 'operate.notes.create',
  personalDataView: 'operate.personalData.view',
  videoLive: 'video.live',
  videoPlayback: 'video.playback',
  videoPtz: 'video.ptz',
  videoExport: 'video.export',
  automationsView: 'automations.view',
  automationsAnswer: 'automations.answer',
} as const;

/** The caller's permissions, held anywhere (`GET /api/v1/me/permissions`, for UI gating only; the server re-checks). */
export interface Permissions {
  /** True once the list is loaded. */
  readonly ready: boolean;
  /** Whether the caller holds the permission somewhere; false until loaded. */
  has(code: string): boolean;
  /** The codes held (empty until loaded). */
  readonly codes: readonly string[];
}

/** Reads `GET /api/v1/me/permissions` once per session (cached five minutes); not at all while `enabled` is false. */
export function usePermissions(enabled = true): Permissions {
  const query = useApiQuery<{ permissions: string[] }>('/api/v1/me/permissions', undefined, {
    staleTime: 300_000,
    enabled,
  });
  const list = query.data?.permissions;
  return useMemo(() => {
    const held = new Set(list ?? []);
    return { ready: list !== undefined, has: (code: string) => held.has(code), codes: list ?? [] };
  }, [list]);
}
