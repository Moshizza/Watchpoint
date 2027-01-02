import { readWhole, type ApiClient, type DownloadedFile, type Schemas } from '@watchpoint/api-client';
import { ifMatch, type LocalizedName } from '../shared/configApi.ts';
import type { SettingsSchema } from './settings.ts';

/** A message of the server or of a connector: a translation key with its arguments. */
export interface Message {
  key: string;
  args: Record<string, unknown>;
}

export type PackageState = 'found' | 'invalid' | 'verified' | 'active' | 'disabled' | 'removed';

export interface PackageProblem {
  severity: 'error' | 'warning';
  source: string;
  path: string;
  code: string;
  args: Record<string, unknown>;
}

export interface PackageConnector {
  serverType: string;
  features: string[];
  supportedVendorVersions: string;
  hasLocator: boolean;
}

/** `GET /packages` (IRT §10, `PackageInfo`): one version of a package. */
export interface PackageRecord {
  id: string;
  version: string;
  state: PackageState;
  vendor: string;
  category: string;
  source: 'builtin' | 'user';
  filePath: string | null;
  connectors: PackageConnector[];
  licence: { class: string; featureKey: string | null };
  platforms: string[];
  /** `inProcessAllowed` or `isolatedRequired`. */
  isolation: string;
  problems: PackageProblem[];
  signedByDevelopmentKey: boolean;
  discoveredAt: string;
}

/** `GET /packages/{id}/versions/{version}`: with the index of the documentation. */
export interface PackageDetailsRecord extends PackageRecord {
  docs: string[];
}

export interface SecretField {
  id: string;
  /** `password`, `token`, `certificate`, `privateKey`… */
  kind: string;
  required: boolean;
  /** A family of secrets named `<id>:<name>`, one per named item of the settings (SCM §5.3). */
  pattern?: boolean | null;
}

/** `GET …/connectors/{serverType}/settings-schema`. */
export interface ConnectorSettings {
  serverType: string;
  settings: SettingsSchema;
  secrets: SecretField[];
  uiHints: SettingsSchema['x-wp-ui'] | null;
}

export type ConnectionState =
  'configured' | 'disabled' | 'starting' | 'connected' | 'degraded' | 'reconnecting' | 'faulted' | 'stopping';

export type HostModeName = 'inProcess' | 'isolated' | 'remote';

export interface ConnectionCounters {
  observationsAccepted: number;
  observationsRejected: number;
  unknownDevices: number;
  commandsSucceeded: number;
  commandsFailed: number;
  commandLatencyP95Ms: number;
  /** Values whose source time was before that of the value before them: a connector or a clock to look at. */
  sourceTimesBack: number;
}

export interface ConnectionStatusRecord {
  state: ConnectionState;
  reason: Message | null;
  since: string;
  restartCount: number;
  lastConnectedAt: string | null;
  counters: ConnectionCounters;
  /** What the inventory does now and why the last one failed (IRT §7.4). */
  inventory: Schemas['ConnectionInventoryDto'] | null;
}

/** `GET /connections` and `GET /connections/{id}`. */
export interface ConnectionRecord {
  id: string;
  name: LocalizedName;
  packageId: string;
  packageVersion: string;
  serverType: string;
  settings: Record<string, unknown>;
  /** The secrets that are set (never a value). */
  secrets: Record<string, 'set'>;
  locationId: string;
  hostMode: HostModeName;
  hostId: string | null;
  enabled: boolean;
  autoImport: boolean;
  describeInterval: string;
  protocolTraceUntil: string | null;
  version: number;
  status: ConnectionStatusRecord;
  /** The newest active package version the connection could move to (IRT §11). */
  updateAvailable?: string | null;
  upgrading?: boolean;
  /** It is being deleted, with its servers and devices (IRT §7.1). */
  deleting?: boolean;
}

/** What a deletion of the connection takes with it, and what names something of that (`GET …/deletion`). */
export interface ConnectionDeletion {
  servers: number;
  devices: number;
  /** All in number; those the caller may see by name, and how many more there are. */
  uses: { count: number; references: { kind: string; id: string; name: string }[]; more: number };
}

export type UpgradePhase = 'requested' | 'switching' | 'canary' | 'rollingBack' | 'upgraded' | 'rolledBack' | 'refused';

/** The newest upgrade of a connection. */
export interface UpgradeRecord {
  fromVersion: string;
  toVersion: string;
  phase: UpgradePhase;
  reason: Message | null;
  startedAt: string;
  finishedAt: string | null;
  eventsMissingSince: string | null;
  instanceAbandoned: boolean;
}

export type BatchStatus =
  'awaitingApproval' | 'running' | 'completed' | 'stopped' | 'cancelled' | 'rejected' | 'expired';

export interface UpgradeChange {
  /** The connection, for who may approve it but not read connections. */
  name: ConnectionRecord['name'];
  packageId: string;
  serverType: string;
  connectionId: string;
  current: Record<string, unknown>;
  next: Record<string, unknown> | null;
  problem: string | null;
  newSecrets: string[];
  changedSinceRequest: boolean;
}

/** A bulk upgrade, or a request for an upgrade that waits for a second person. */
export interface UpgradeBatch {
  id: string;
  toVersion: string;
  status: BatchStatus;
  items: { connectionId: string; status: 'pending' | 'running' | 'upgraded' | 'failed' }[];
  requestedBy: string;
  requestedByName?: string | null;
  requestedAt: string;
  approvedBy: string | null;
  expiresAt: string | null;
  stoppedAt: string | null;
  reason: Message | null;
  nextAt: string | null;
  finishedAt: string | null;
  changes?: UpgradeChange[] | null;
}

export interface NewConnection {
  name: LocalizedName;
  packageId: string;
  packageVersion: string;
  serverType: string;
  settings: Record<string, unknown>;
  secrets: Record<string, string>;
  locationId: string;
  autoImport: boolean;
  startNow: boolean;
  hostMode?: HostModeName;
  hostId?: string;
}

export interface ConnectionPatch {
  name?: LocalizedName;
  settings?: Record<string, unknown>;
  secrets?: Record<string, string>;
  locationId?: string;
  autoImport?: boolean;
  describeInterval?: string;
  hostMode?: HostModeName;
}

export interface TestRequest {
  packageId: string;
  packageVersion: string;
  serverType: string;
  settings: Record<string, unknown>;
  secrets: Record<string, string>;
  /** The connection whose stored secrets are used where none is given. */
  connectionId?: string;
}

/** `POST /connections/test`. */
export interface TestResult {
  success: boolean;
  /** A `FailureCategory` in camelCase. */
  failure: string | null;
  message: Message | null;
  identity?: { model: string | null; version: string | null; serial: string | null } | null;
}

/** `GET /connections/{id}/events`. */
export interface ConnectionEventRecord {
  at: string;
  state: ConnectionState;
  reason: Message | null;
}

export interface DiagnosticItem {
  id: string;
  label: Message;
  /** A `WpValue` in its full form (`{ k, v }`). */
  value: { k: string; v?: unknown };
  level: 'info' | 'warning' | 'error';
}

/** An action a connector declares (IRT §10); `parameters` is a parameter schema (SCM §4.4). */
export interface DiagnosticAction {
  id: string;
  parameters?: SettingsSchema | null;
  /** The action changes the equipment itself: the user confirms it first. */
  writesToDevice: boolean;
}

/** `GET /connections/{id}/diagnostics`; `actions` is absent while the server does not list them (T1.16e). */
export interface Diagnostics {
  items: DiagnosticItem[];
  actions: DiagnosticAction[];
}

export interface InventoryItem {
  nativeId: string;
  typeId: string;
  typeVersion: string;
  vendorName: string;
}

/** The result of a discovery job. */
export interface Inventory {
  isComplete: boolean;
  servers: InventoryItem[];
  devices: (InventoryItem & { serverNativeId: string; parentNativeId?: string | null })[];
}

/** `POST /connections/{id}/rediscover`. */
export interface Reconciliation {
  unchanged: number;
  updated: number;
  orphaned: number;
  restored: number;
  newDiscovered: number;
  imported: number;
  warnings: { code: string; nativeId: string }[];
}

export type DiscoveredStatus = 'new' | 'ignored' | 'imported';

/** `GET /connections/{id}/discovered` (REG §9): a device the system reports and the registry does not hold (yet). */
export interface DiscoveredRecord {
  nativeId: string;
  kind: string;
  serverNativeId: string;
  parentNativeId: string | null;
  type: { id: string; version: string };
  vendorName: string;
  /** What the system says of it; `suggestedLocation` names the place where it is (REG §8). */
  vendorAttributes?: Record<string, { k: string; v?: unknown }>;
  status: DiscoveredStatus;
}

export interface ImportOverride {
  locationId?: string;
  tags?: string[];
}

export interface JobRecord {
  jobId: string;
  kind: string;
  status: JobStatus;
  progress: number;
  progressMessageKey: string | null;
  result: unknown;
  error: { code: string; messageKey?: string; args?: Record<string, unknown> } | null;
}

export type JobStatus = 'running' | 'succeeded' | 'failed' | 'cancelled';

export interface HostRecord {
  id: string;
  kind: 'isolated' | 'remote';
  name: LocalizedName;
  state: string;
  enabled: boolean;
}

/** The devices, types and servers a connection brought (`GET /servers?connection=`). */
export interface ConnectionServer {
  id: string;
  displayName: string | LocalizedName | null;
  vendorName: string;
  nativeId: string;
}

const part = encodeURIComponent;
const packagePath = (id: string, version: string) => `/api/v1/packages/${part(id)}/versions/${part(version)}`;
const connectionPath = (id: string) => `/api/v1/connections/${part(id)}`;

/** The package, connection, discovery and host endpoints of the integrations pages (UIF §7). */
export function integrationsApi(api: ApiClient) {
  const get = async <T>(path: string) => (await api.send<T>('GET', path)).body;
  const post = async <T>(path: string, body?: unknown) =>
    (await api.send<T>('POST', path, body === undefined ? {} : { body })).body;
  const all = <T>(path: string, query?: Readonly<Record<string, string>>) => readWhole<T>(api, path, query);
  return {
    packages: () => all<PackageRecord>('/api/v1/packages'),
    package: (id: string, version: string) => get<PackageDetailsRecord>(packagePath(id, version)),
    packageDoc: async (id: string, version: string, path: string) =>
      (
        await api.download('GET', `${packagePath(id, version)}/docs/${path.split('/').map(part).join('/')}`)
      ).blob.text(),
    settingsSchema: (id: string, version: string, serverType: string) =>
      get<ConnectorSettings>(`${packagePath(id, version)}/connectors/${part(serverType)}/settings-schema`),
    setPackageEnabled: (id: string, version: string, enabled: boolean) =>
      post<unknown>(`${packagePath(id, version)}/${enabled ? 'enable' : 'disable'}`),
    removePackage: (id: string, version: string) => api.send<unknown>('DELETE', packagePath(id, version)),
    install: async (file: File, onProgress: (progress: number) => void) =>
      (await api.upload('/api/v1/packages', file, onProgress)) as PackageRecord,

    connections: () => all<ConnectionRecord>('/api/v1/connections'),
    connection: (id: string) => get<ConnectionRecord>(connectionPath(id)),
    createConnection: (connection: NewConnection) => post<ConnectionRecord>('/api/v1/connections', connection),
    patchConnection: (id: string, patch: ConnectionPatch, version: number) =>
      api.send<ConnectionRecord>('PATCH', connectionPath(id), { body: patch, headers: ifMatch(version) }),
    connectionDeletion: (id: string) => get<ConnectionDeletion>(`${connectionPath(id)}/deletion`),
    deleteConnection: (id: string) => api.send<unknown>('DELETE', `${connectionPath(id)}?deleteDevices=true`),
    testConnection: (request: TestRequest) => post<TestResult>('/api/v1/connections/test', request),
    operate: (id: string, action: 'start' | 'stop' | 'restart') =>
      post<ConnectionRecord>(`${connectionPath(id)}/${action}`),
    events: async (id: string, from: string, to: string) =>
      (await get<{ items: ConnectionEventRecord[] }>(`${connectionPath(id)}/events?from=${part(from)}&to=${part(to)}`))
        .items,
    diagnostics: (id: string) => get<Diagnostics>(`${connectionPath(id)}/diagnostics`),
    runDiagnostic: (id: string, actionId: string, args: Record<string, unknown>, confirm: boolean) =>
      post<{ message: Message | null }>(`${connectionPath(id)}/diagnostics/${part(actionId)}`, {
        args,
        ...(confirm ? { confirm } : {}),
      }),
    startTrace: (id: string, duration: string) =>
      post<ConnectionRecord>(`${connectionPath(id)}/protocol-trace`, { duration }),
    downloadTrace: (id: string): Promise<DownloadedFile> => api.download('GET', `${connectionPath(id)}/protocol-trace`),

    discover: (id: string) => post<{ jobId: string }>(`${connectionPath(id)}/discover`),
    job: (id: string) => get<JobRecord>(`/api/v1/jobs/${part(id)}`),
    rediscover: (id: string) => post<Reconciliation>(`${connectionPath(id)}/rediscover`),
    discovered: (id: string) => all<DiscoveredRecord>(`${connectionPath(id)}/discovered`),
    importDiscovered: (
      id: string,
      request: { nativeIds: string[]; overrides: Record<string, ImportOverride>; defaultLocation: string },
    ) => post<Schemas['ImportedDto']>(`${connectionPath(id)}/discovered/import`, request),
    discoveredCounts: (id: string) => get<Schemas['DiscoveredCountsDto']>(`${connectionPath(id)}/discovered/counts`),
    checkUpgrade: (id: string, toVersion: string, secrets: Record<string, string>) =>
      post<{ settings: Record<string, unknown> }>(`${connectionPath(id)}/upgrade/check`, { toVersion, secrets }),
    startUpgrade: (id: string, toVersion: string, secrets: Record<string, string>) =>
      post<unknown>(`${connectionPath(id)}/upgrade`, { toVersion, secrets }),
    upgrade: async (id: string) => (await get<UpgradeRecord | undefined>(`${connectionPath(id)}/upgrade`)) ?? null,
    cancelUpgrade: (id: string) => post<unknown>(`${connectionPath(id)}/upgrade/cancel`),
    createBatch: (toVersion: string, connectionIds: string[], canaryId: string) =>
      post<UpgradeBatch>('/api/v1/connections/upgrades', { toVersion, connectionIds, canaryId }),
    batches: () => all<UpgradeBatch>('/api/v1/connections/upgrades'),
    batch: (id: string) => get<UpgradeBatch>(`/api/v1/connections/upgrades/${part(id)}`),
    approveBatch: (id: string) => post<UpgradeBatch>(`/api/v1/connections/upgrades/${part(id)}/approve`),
    rejectBatch: (id: string, reason: string) =>
      post<unknown>(`/api/v1/connections/upgrades/${part(id)}/reject`, { reason }),
    cancelBatch: (id: string) => post<unknown>(`/api/v1/connections/upgrades/${part(id)}/cancel`),
    approvalRequired: async () =>
      (await get<{ approvalRequiredFor: string[] }>('/api/v1/config/settings')).approvalRequiredFor.includes(
        'integrations.connection',
      ),
    hosts: () => all<HostRecord>('/api/v1/hosts'),
    servers: (id: string) => all<ConnectionServer>('/api/v1/servers', { connection: id, view: 'configuration' }),
  };
}

export type IntegrationsApi = ReturnType<typeof integrationsApi>;
