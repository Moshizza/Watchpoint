import { useApiClient } from '@watchpoint/api-client/react';
import { useMemo } from 'react';

export type LicenceState = 'trial' | 'licensed' | 'grace' | 'restricted' | 'unlicensed' | 'unknown';

export interface LicenceIssue {
  kind: string;
  since: string;
  graceUntil: string | null;
  /** What the finding is about; only for who sees the details. */
  details?: { first?: unknown; second?: unknown; reason?: unknown } | null;
}

/** `GET /licensing/status` (LIC §11); the last three only for a caller with `config.licence`. */
export interface LicenceStatus {
  state: LicenceState;
  issues: LicenceIssue[];
  evaluatedAt: string;
  licence: {
    licenceId: string;
    version: number;
    edition: string;
    modelKind: string;
    validUntil: string | null;
    /** `chipKey`: whether this node has the key the entry names; null when it names none. */
    nodeMatches: { nodeId: string; matchedCount: number; chipKey: boolean | null }[];
  } | null;
  usage:
    | (Record<UsageName, number> & { features: string[]; unitsByClass: UnitShare[]; unitsByCategory: UnitShare[] })
    | null;
  quotas: Partial<Record<UsageName, number | null>> | null;
  licensedFeatures: string[] | null;
  /** Node id to name, for the nodes this site knows. */
  nodeNames: Record<string, string> | null;
}

/** A part of the device units: a licence class or a category. */
export interface UnitShare {
  name: string;
  devices: number;
  units: number;
}

export const usageNames = ['deviceUnits', 'desktopSeats', 'webSeats', 'mobileUsers', 'nodes', 'remoteHosts'] as const;
export type UsageName = (typeof usageNames)[number];

/** Whether the node has a key in its security chip that a licence can name, and if not, why (LIC §5.4). */
export type ChipState = 'present' | 'missing' | 'virtual' | 'unusable' | 'notSupported';

export const requestKinds = ['activation', 'modification', 'rehost', 'renewal'] as const;
export type RequestKind = (typeof requestKinds)[number];

export interface RequestForm {
  kind: RequestKind;
  activationCode: string;
  message: string;
  country: string;
}

export interface PreparedRequest {
  id: string;
  kind: RequestKind;
  document: string;
  sha256: string;
  status: string;
  createdAt: string;
}

export interface RequestSummary {
  id: string;
  kind: RequestKind;
  status: string;
  createdAt: string;
  message: string | null;
}

export interface UnitsForecast {
  current: number;
  added: number;
  projected: number;
  limit: number | null;
}

/** The largest licence file the panel reads; the server's own limit is the one that counts. */
export const maxLicenceBytes = 256 * 1024;

export function useLicenceApi() {
  const api = useApiClient();
  return useMemo(() => {
    const send = async <T>(method: string, path: string, body?: unknown): Promise<T> =>
      (await api.send<T>(method, path, body === undefined ? undefined : { body })).body;
    const base = '/api/v1/licensing';
    return {
      status: () => send<LicenceStatus>('GET', `${base}/status`),
      requests: () => send<{ items: RequestSummary[]; online: boolean; chip: ChipState }>('GET', `${base}/requests`),
      request: (id: string) => send<PreparedRequest>('GET', `${base}/requests/${id}`),
      prepare: (form: RequestForm) => send<PreparedRequest>('POST', `${base}/requests`, form),
      file: (id: string) => api.download('POST', `${base}/requests/${id}/file`),
      submit: (id: string, sha256: string, stepUpToken: string) =>
        send<undefined>('POST', `${base}/requests/${id}/submit`, { sha256, stepUpToken }),
      close: (id: string) => send<undefined>('POST', `${base}/requests/${id}/close`),
      importLicence: (licence: string, stepUpToken: string) =>
        send<unknown>('POST', `${base}/licence`, { licence, stepUpToken }),
      forecast: (draft: string) => send<UnitsForecast>('GET', `${base}/forecast?draft=${encodeURIComponent(draft)}`),
    };
  }, [api]);
}
