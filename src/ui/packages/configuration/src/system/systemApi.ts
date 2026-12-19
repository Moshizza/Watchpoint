import type { ApiClient } from '@watchpoint/api-client';
import { useOperation } from '@watchpoint/operation';
import { useMemo } from 'react';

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
  };
}

export type SystemApi = ReturnType<typeof systemApi>;

/** The system API over the shell's client. */
export function useSystemApi(): SystemApi {
  const { api } = useOperation();
  return useMemo(() => systemApi(api), [api]);
}
