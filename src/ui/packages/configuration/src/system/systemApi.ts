import { readWhole, type ApiClient, type Schemas } from '@watchpoint/api-client';
import { useOperation } from '@watchpoint/operation';
import { useMemo } from 'react';
import type { Page } from '../users/usersApi.ts';

/** `GET /workstations` item (`WorkstationDto`, IDN §12.1). */
export interface WorkstationRecord {
  id: string;
  name: string;
  os: string;
  osVersion: string | null;
  shellVersion: string;
  enrolledAt: string;
  enrolledBy: string | null;
  lastSeenAt: string | null;
  certificateNotAfter: string;
  revokedAt: string | null;
}

/** State of an enrolled workstation shown in the grid (UIF §11). */
export type WorkstationState = 'active' | 'revoked' | 'expired';

/** Revoked wins over an expired certificate; otherwise the certificate's end decides. */
export function workstationState(workstation: WorkstationRecord, now: Date): WorkstationState {
  if (workstation.revokedAt !== null) {
    return 'revoked';
  }
  return new Date(workstation.certificateNotAfter).getTime() <= now.getTime() ? 'expired' : 'active';
}

/** `POST /workstations/enrolment-codes` answer (`CodeDto`): shown once. */
export interface EnrolmentCode {
  code: string;
  expiresAt: string;
}

/** Notification mode during maintenance (MNT §5.1; `PeriodDto` gives it PascalCase, requests send camelCase). */
export type MaintenanceNotifications = 'continue' | 'suppress' | 'criticalOnly';
export const maintenanceNotifications: readonly MaintenanceNotifications[] = ['continue', 'suppress', 'criticalOnly'];

/** Scope of a maintenance period: the whole site or some locations (subtrees). */
export interface MaintenanceScope {
  wholeSite: boolean;
  locations?: string[];
}

/** `GET /maintenance` item (`PeriodDto`, MNT §7). */
export interface MaintenancePeriod {
  id: string;
  wholeSite: boolean;
  locations: string[] | null;
  reason: string;
  startedBy: string;
  startedAt: string;
  expectedEnd: string;
  autoEnd: boolean;
  notifications: string;
  pauseNonSafetyAutomations: boolean;
  notifyGroup: string | null;
  endedAt: string | null;
  endedBy: string | null;
  endReason: string | null;
  version: number;
}

/** `POST /maintenance/impact` answer (`ImpactDto`). */
export interface MaintenanceImpact {
  operationSessionsToClose: number;
  usersLockedOut: { userId: string; displayName: string }[];
  usersKeepingAccess: { userId: string; displayName: string }[];
  devicesAffected: number;
  openAlarmsAffected: number;
  /** Translation keys (`maintenance.stillRunning.*`). */
  stillRunning: string[];
  confirmationToken: string;
}

/** `POST /maintenance` body (`StartBody`). */
export interface StartMaintenance {
  scope: MaintenanceScope;
  reason: string;
  expectedEnd: string;
  autoEnd: boolean;
  notifications: MaintenanceNotifications;
  pauseNonSafetyAutomations: boolean;
  notifyGroup?: string;
  impactConfirmationToken: string;
}

/** Bounds of a maintenance period's expected end (MNT: after now + 5 min, at most now + 30 days). */
export const maintenanceEndBounds = { minMs: 5 * 60_000, maxMs: 30 * 24 * 3_600_000 } as const;

/** Audit outcome and severity (AUD, camelCase in JSON). */
export type AuditOutcome = 'success' | 'failure' | 'denied';
export type AuditSeverity = 'normal' | 'sensitive' | 'critical';
export const auditOutcomes: readonly AuditOutcome[] = ['success', 'failure', 'denied'];
export const auditSeverities: readonly AuditSeverity[] = ['normal', 'sensitive', 'critical'];
/** Action families of the audit catalogue (`audit.action.<family>.*`): the prefix tree's roots. */
export const auditFamilies = [
  'identity',
  'config',
  'rights',
  'commands',
  'alarms',
  'secrets',
  'maintenance',
  'integrations',
  'privacy',
  'audit',
  'licence',
] as const;

/** `GET /audit` item (`EntryDto`, AUD §7). */
export interface AuditEntry {
  id: number;
  chainId: string;
  sequence: number;
  occurredAt: string;
  recordedAt: string;
  action: string;
  actionLabel: string | null;
  outcome: AuditOutcome;
  severity: AuditSeverity;
  actor: {
    kind: string;
    id: string | null;
    displayName: string;
    client: string | null;
    workstation: string | null;
    ipAddress: string | null;
    via: string | null;
  };
  /** `label`: the name, for a reader who may see the object; the last one when it is `deleted`. */
  objects: { type: string; id: string | null; label?: string | null; deleted?: boolean }[];
  reason: string | null;
  details: unknown;
  correlationId: string | null;
}

/** Filters of the audit viewer, mapped one to one to `GET /audit` query parameters. */
export interface AuditFilter {
  from: string;
  to: string;
  actor?: string[];
  action?: string[];
  objectType?: string;
  objectId?: string;
  outcome?: AuditOutcome;
  minSeverity?: AuditSeverity;
  correlationId?: string;
  text?: string;
  /** By time; the server's default is newest first. */
  sort?: 'asc' | 'desc';
}

/** The query string of an audit filter (repeated `actor` and `action`). */
export function auditQuery(filter: AuditFilter): URLSearchParams {
  const params = new URLSearchParams({ from: filter.from, to: filter.to });
  for (const actor of filter.actor ?? []) {
    params.append('actor', actor);
  }
  for (const action of filter.action ?? []) {
    params.append('action', action);
  }
  for (const key of ['objectType', 'objectId', 'outcome', 'minSeverity', 'correlationId', 'text', 'sort'] as const) {
    const value = filter[key];
    if (value !== undefined && value !== '') {
      params.set(key, value);
    }
  }
  return params;
}

/** `GET /audit/verification` item (`VerificationReport`). */
export interface VerificationReport {
  chainId: string;
  from: number;
  to: number;
  recordsChecked: number;
  valid: boolean;
  issues: { kind: string; sequence: number; message: string }[];
  at: string;
}

/** `GET /jobs/{id}` (`JobDto`, API §5.6). */
export interface JobRecord {
  jobId: string;
  kind: string;
  status: 'running' | 'succeeded' | 'failed' | 'cancelled';
  progress: number;
  error?: { code: string } | null;
}

const enc = encodeURIComponent;

/** The system endpoints of the configuration side's system pages (UIF §11). */
export function systemApi(api: ApiClient) {
  const get = async <T>(path: string): Promise<T> => (await api.send<T>('GET', path)).body;
  return {
    workstations: () => get<WorkstationRecord[]>('/api/v1/workstations'),
    createEnrolmentCode: async (body: { name?: string; validMinutes?: number }) =>
      (await api.send<EnrolmentCode>('POST', '/api/v1/workstations/enrolment-codes', { body })).body,
    revokeWorkstation: async (id: string) => {
      await api.send('POST', `/api/v1/workstations/${enc(id)}/revoke`);
    },
    activeMaintenance: async () => (await get<{ items: MaintenancePeriod[] }>('/api/v1/maintenance')).items,
    maintenanceImpact: async (scope: MaintenanceScope) =>
      (await api.send<MaintenanceImpact>('POST', '/api/v1/maintenance/impact', { body: { scope } })).body,
    startMaintenance: async (body: StartMaintenance) =>
      (await api.send<MaintenancePeriod>('POST', '/api/v1/maintenance', { body })).body,
    extendMaintenance: async (period: MaintenancePeriod, expectedEnd: string) =>
      (
        await api.send<MaintenancePeriod>('PATCH', `/api/v1/maintenance/${enc(period.id)}`, {
          body: { expectedEnd },
          headers: { 'If-Match': `"${String(period.version)}"` },
        })
      ).body,
    endMaintenance: async (id: string) =>
      (await api.send<MaintenancePeriod>('POST', `/api/v1/maintenance/${enc(id)}/end`)).body,
    audit: (filter: AuditFilter, cursor?: string, limit = 200) => {
      const params = auditQuery(filter);
      params.set('limit', String(limit));
      if (cursor !== undefined) {
        params.set('cursor', cursor);
      }
      return get<Page<AuditEntry>>(`/api/v1/audit?${params.toString()}`);
    },
    auditEntry: (id: number) => get<AuditEntry>(`/api/v1/audit/${String(id)}`),
    exportAudit: (filter: AuditFilter) => {
      const params = auditQuery(filter);
      params.set('format', 'csv');
      return api.download('GET', `/api/v1/audit/export?${params.toString()}`);
    },
    verification: () => readWhole<VerificationReport>(api, '/api/v1/audit/verification'),
    verifyNow: async () => (await api.send<JobRecord>('POST', '/api/v1/audit/verification', { body: {} })).body,
    biAccess: () => get<Schemas['BiAccessDto']>('/api/v1/reports/bi'),
    setBiPassword: async (version: string) =>
      (await api.send<Schemas['BiPasswordDto']>('POST', '/api/v1/reports/bi/password', { body: { version } })).body,
    disableBi: async () => {
      await api.send('DELETE', '/api/v1/reports/bi/password');
    },
    job: (id: string) => get<JobRecord>(`/api/v1/jobs/${enc(id)}`),
  };
}

export type SystemApi = ReturnType<typeof systemApi>;

/** The system API over the shell's client. */
export function useSystemApi(): SystemApi {
  const { api } = useOperation();
  return useMemo(() => systemApi(api), [api]);
}
