import { useApiClient } from '@watchpoint/api-client/react';
import { useMemo } from 'react';

export type LicenceState = 'trial' | 'licensed' | 'grace' | 'restricted' | 'unlicensed' | 'unknown';

export interface LicenceIssue {
  kind: string;
  since: string;
  graceUntil: string | null;
  /** What the finding is about; only for who sees the details. */
  details?: { first?: unknown; second?: unknown; reason?: unknown; features?: unknown; scripts?: unknown } | null;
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
    | (Record<Exclude<UsageName, 'remoteHosts'>, number> & {
        /** Null while the server does not know them. */
        remoteHosts: number | null;
        features: string[];
        /** False while these may not be all features in use. */
        featuresKnown?: boolean;
        unitsByClass: UnitShare[];
        unitsByCategory: UnitShare[];
      })
    | null;
  quotas: Partial<Record<UsageName, number | null>> | null;
  /** The day of the commit this version was built from; null when the build does not know it. */
  releasedOn: string | null;
  licensedFeatures: string[] | null;
  /** Node id to name, for the nodes this site knows. */
  nodeNames: Record<string, string> | null;
  /** The nodes with fewer than five hardware parts; none for a licence that checks in online. */
  weakNodes: WeakNode[] | null;
  /** The check-in with the portal; none for a licence that has none. */
  checkIn: {
    /** No portal is set on this server: it cannot check in. */
    portalMissing: boolean;
    lastSuccessAt: string | null;
    failure: 'unreachable' | 'clock' | 'refused' | 'unexpected' | 'revoked' | 'key' | 'noAnswerKey' | null;
  } | null;
}

/** A node with fewer than five hardware parts, and no key in a chip that it goes by instead (LIC §5.2). */
export interface WeakNode {
  nodeId: string;
  name: string;
  missing: ('board' | 'cpu' | 'os' | 'disk' | 'nic')[];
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
  weakNodes: WeakNode[];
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

export type WarningChannel = 'email' | 'sms' | 'webhook';

/** Who is warned of what, when and how (LIC §10). */
export interface WarningSettings {
  recipients: { kind: 'user' | 'group' | 'contact'; id: string }[];
  email: boolean;
  sms: boolean;
  webhooks: string[];
  daysBefore: number[];
  dailyInGrace: boolean;
  tell: { term: boolean; checkIn: boolean; grace: boolean; restriction: boolean };
}

export interface WarningState {
  status: 'waiting' | 'sent' | 'failed' | 'notSent';
  at: string;
  nextAttemptAt: string | null;
  error: string | null;
}

export interface WarningReach {
  channel: WarningChannel;
  problem: string | null;
  warning: WarningState | null;
  test: WarningState | null;
}

export interface Warnings {
  settings: WarningSettings;
  /** The names of `settings.recipients`, in their order. */
  names: string[];
  channels: { kind: WarningChannel; instance: string; room: boolean }[];
  /** Everybody who is warned, groups opened; a webhook endpoint has no recipient. */
  people: {
    recipient: { kind: string; id: string } | null;
    name: string;
    problem: string | null;
    channels: WarningReach[];
  }[];
  etag: string | null;
}

/** The largest licence file the panel reads; the server's own limit is the one that counts. */
export const maxLicenceBytes = 256 * 1024;

export function useLicenceApi() {
  const api = useApiClient();
  return useMemo(() => {
    const send = async <T>(method: string, path: string, body?: unknown): Promise<T> =>
      (await api.send<T>(method, path, body === undefined ? undefined : { body })).body;
    const base = '/api/v1/licensing';
    const withEtag = (answer: { body: Omit<Warnings, 'etag'>; headers: Headers }): Warnings => ({
      ...answer.body,
      etag: answer.headers.get('ETag'),
    });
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
        send<{ portalMissing: boolean }>('POST', `${base}/licence`, { licence, stepUpToken }),
      warnings: async () => withEtag(await api.send<Omit<Warnings, 'etag'>>('GET', `${base}/warnings`)),
      saveWarnings: async (body: WarningSettings, etag: string | null) =>
        withEtag(
          await api.send<Omit<Warnings, 'etag'>>('PUT', `${base}/warnings`, {
            body,
            ...(etag === null ? {} : { headers: { 'If-Match': etag } }),
          }),
        ),
      testWarnings: () => send<undefined>('POST', `${base}/warnings/test`),
      forecast: (draft: string) => send<UnitsForecast>('GET', `${base}/forecast?draft=${encodeURIComponent(draft)}`),
    };
  }, [api]);
}
