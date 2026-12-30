import { page, type Handler } from '@watchpoint/operation/testing';
import type {
  ConnectionRecord,
  ConnectorSettings,
  DiscoveredRecord,
  Inventory,
  PackageRecord,
} from '../integrations/integrationsApi.ts';
import type { ConfigOptions } from './fixtures.tsx';
import { renderRegistry } from './registry.tsx';

const n = (text: string) => ({ default: text, translations: {} });

export const acme = 'acme.integration.nvr';

export function pkg(id: string, version: string, extra: Partial<PackageRecord> = {}): PackageRecord {
  return {
    id,
    version,
    state: 'active',
    vendor: 'Acme',
    category: 'videoSurveillance',
    source: 'user',
    filePath: `${id}-${version}.wpkg`,
    connectors: [
      { serverType: 'acme.nvr', features: ['discovery'], supportedVendorVersions: '>=4.0', hasLocator: false },
    ],
    licence: { class: 'commercial', featureKey: null },
    platforms: ['linux-x64', 'win-x64'],
    isolation: 'inProcessAllowed',
    problems: [],
    signedByDevelopmentKey: false,
    discoveredAt: '2026-12-01T00:00:00Z',
    ...extra,
  };
}

export const packagesData: PackageRecord[] = [
  pkg(acme, '1.2.0'),
  pkg(acme, '1.10.0'),
  pkg('watchpoint.integration.ping', '1.0.0', {
    vendor: 'Watchpoint',
    category: 'itInfrastructure',
    source: 'builtin',
    connectors: [{ serverType: 'net.probe', features: [], supportedVendorVersions: '', hasLocator: false }],
  }),
  pkg('dev.integration.door', '0.1.0', {
    vendor: 'Dev',
    category: 'accessControl',
    signedByDevelopmentKey: true,
    isolation: 'isolatedRequired',
    connectors: [{ serverType: 'dev.door', features: [], supportedVendorVersions: '', hasLocator: false }],
  }),
  pkg('bad.integration.fire', '2.0.0', {
    vendor: 'Bad',
    state: 'invalid',
    problems: [
      { severity: 'error', source: 'signature.sig', path: '', code: 'irt.package.unsigned', args: {} },
      {
        severity: 'warning',
        source: 'manifest.json',
        path: '/x',
        code: 'irt.package.platform_unsupported',
        args: { platform: 'win-arm64' },
      },
    ],
  }),
  pkg('off.integration.audio', '3.0.0', { vendor: 'Off', state: 'disabled' }),
];

/** Texts of the packages, as `GET /i18n/{culture}/types` adds them. */
export const typesBundle = {
  types: {
    acme: { nvr: { name: 'Acme NVR' }, camera: { name: 'Acme camera' } },
    net: { probe: { name: 'Network probe' } },
    dev: { door: { name: 'Dev door' } },
  },
  packages: {
    acme: {
      integration: {
        nvr: {
          name: 'Acme video',
          description: 'Acme recorders and cameras',
          settings: { host: { label: 'Host', description: 'Name or address' }, port: { label: 'Port' } },
          messages: { slow: 'The recorder answers slowly.', wrote: 'Relay {relay} switched.' },
          diagnostics: { actions: { ping: 'Ping the recorder', relay: 'Switch a relay' }, streams: 'Open streams' },
          errors: { acme: { host_unknown: 'No recorder at {host}.' } },
        },
      },
    },
  },
};

export const settingsData: ConnectorSettings = {
  serverType: 'acme.nvr',
  settings: {
    type: 'object',
    required: ['host'],
    properties: {
      host: { type: 'string', minLength: 1 },
      port: { type: 'integer', minimum: 1, maximum: 65535, default: 8000 },
      tls: { type: 'boolean', default: false },
      caFile: { type: 'string' },
      polling: {
        type: 'object',
        properties: { interval: { type: 'duration', default: 'PT5S', minimum: 'PT0.2S', maximum: 'PT1H' } },
      },
      channels: {
        type: 'array',
        'x-wp-items': {
          type: 'object',
          required: ['id'],
          properties: {
            id: { type: 'string' },
            port: { type: 'integer' },
            options: { type: 'object', properties: { fps: { type: 'integer' } } },
          },
        },
        'x-wp-ui': { widget: 'table', csv: true, columns: ['id', 'port'] },
      },
    },
    'x-wp-ui': {
      groups: [{ id: 'network', fields: ['host', 'port'] }],
      advanced: ['polling'],
      visibleWhen: { caFile: { field: 'tls', equals: true } },
    },
  },
  secrets: [
    { id: 'password', kind: 'password', required: true },
    { id: 'community', kind: 'token', required: false, pattern: true },
  ],
  uiHints: null,
};

export function connection(extra: Partial<ConnectionRecord> = {}): ConnectionRecord {
  return {
    id: 'c1',
    name: n('Main recorder'),
    packageId: acme,
    packageVersion: '1.10.0',
    serverType: 'acme.nvr',
    settings: { host: 'nvr.local' },
    secrets: { password: 'set' },
    locationId: 'bldg',
    hostMode: 'inProcess',
    hostId: null,
    enabled: true,
    autoImport: false,
    describeInterval: 'PT1H',
    protocolTraceUntil: null,
    version: 7,
    status: {
      state: 'connected',
      reason: null,
      since: '2026-12-20T08:00:00.000Z',
      restartCount: 0,
      lastConnectedAt: '2026-12-20T08:00:00.000Z',
      counters: {
        observationsAccepted: 1200,
        observationsRejected: 3,
        unknownDevices: 0,
        commandsSucceeded: 5,
        commandsFailed: 1,
        commandLatencyP95Ms: 42,
        sourceTimesBack: 0,
      },
      inventory: null,
    },
    ...extra,
  };
}

const found = (
  nativeId: string,
  vendorName: string,
  parentNativeId: string | null = null,
  typeId = 'acme.camera',
): DiscoveredRecord => ({
  nativeId,
  kind: 'device',
  serverNativeId: 'nvr',
  parentNativeId,
  type: { id: typeId, version: '1.0.0' },
  vendorName,
  status: 'new',
});

/** nvr › encoder › (cam-1, cam-2), nvr › cam-3; plus one registered and one of an unknown type in the inventory. */
export const discoveredData: DiscoveredRecord[] = [
  found('enc', 'Encoder'),
  found('cam-1', 'Entrance', 'enc'),
  found('cam-2', 'Parking', 'enc'),
  found('cam-3', 'Roof'),
];

const inventoryDevice = (nativeId: string, vendorName: string, parentNativeId: string | null, typeId: string) => ({
  nativeId,
  vendorName,
  parentNativeId,
  typeId,
  typeVersion: '1.0.0',
  serverNativeId: 'nvr',
});

export const inventoryData: Inventory = {
  isComplete: true,
  servers: [{ nativeId: 'nvr', typeId: 'acme.nvr', typeVersion: '1.0.0', vendorName: 'Recorder' }],
  devices: [
    ...discoveredData.map((d) => inventoryDevice(d.nativeId, d.vendorName, d.parentNativeId, d.type.id)),
    inventoryDevice('old', 'Old camera', null, 'acme.camera'),
    inventoryDevice('odd', 'Odd sensor', null, 'acme.sensor'),
  ],
};

export const reconciliationData = {
  unchanged: 1,
  updated: 0,
  orphaned: 0,
  restored: 0,
  newDiscovered: 4,
  imported: 0,
  warnings: [{ code: 'irt.inventory.type_unknown', nativeId: 'odd' }],
};

export const integrationPermissions = [
  'config.integrations.view',
  'config.integrations.edit',
  'config.integrations.install',
  'config.integrations.operate',
  'config.registry.view',
  'config.registry.edit',
];

export interface IntegrationOptions extends ConfigOptions {
  packages?: PackageRecord[];
  connections?: ConnectionRecord[];
}

/** Renders the configuration side with fake packages, connections and a discovery that finds {@link discoveredData}. */
export async function renderIntegrations(options: IntegrationOptions = {}) {
  const packages = options.packages ?? packagesData;
  let connections = options.connections ?? [connection()];
  let discovered = discoveredData;
  const at = (id: string | undefined) => connections.find((c) => c.id === id) ?? {};
  const routes: Record<string, Handler> = {
    'GET /api/v1/packages': () => page(packages),
    'GET /api/v1/packages/{id}/versions/{version}': ({ params }) => ({
      ...packages.find((p) => p.id === params['id'] && p.version === params['version']),
      docs: [],
    }),
    'GET /api/v1/packages/{id}/versions/{version}/connectors/{type}/settings-schema': () => settingsData,
    'GET /api/v1/connections': () => page(connections),
    'GET /api/v1/connections/upgrades': () => page([]),
    'GET /api/v1/connections/{id}': ({ params }) => at(params['id']),
    'GET /api/v1/connections/{id}/events': () => ({ items: [] }),
    'GET /api/v1/connections/{id}/diagnostics': () => ({ items: [], actions: [] }),
    'GET /api/v1/connections/{id}/discovered': () => page(discovered),
    'POST /api/v1/connections': ({ body }) => {
      const sent = body as Partial<ConnectionRecord>;
      const made = connection({
        id: 'c2',
        ...(sent.name === undefined ? {} : { name: sent.name }),
        ...(sent.locationId === undefined ? {} : { locationId: sent.locationId }),
        secrets: {},
        status: { ...connection().status, state: 'starting' },
      });
      connections = [...connections, made];
      return made;
    },
    'POST /api/v1/connections/test': () => ({ success: true, failure: null, message: null, identity: null }),
    'POST /api/v1/connections/{id}/discover': () => ({ jobId: 'job-1', status: 'running' }),
    'POST /api/v1/connections/{id}/rediscover': () => reconciliationData,
    'POST /api/v1/connections/{id}/discovered/import': ({ body }) => {
      const ids = (body as { nativeIds: string[] }).nativeIds;
      discovered = discovered.map((d) => (ids.includes(d.nativeId) ? { ...d, status: 'imported' } : d));
      return { imported: ids.length, leftOut: null };
    },
    'GET /api/v1/connections/{id}/discovered/counts': () => ({
      new: discovered.filter((d) => d.status === 'new').length,
      ignored: 0,
      imported: discovered.filter((d) => d.status === 'imported').length,
    }),
    'GET /api/v1/hosts': () => page([]),
    ...options.routes,
  };
  const harness = await renderRegistry({
    permissions: integrationPermissions,
    typesBundle,
    ...options,
    routes,
  });
  return Object.assign(harness, {
    setConnections: (next: ConnectionRecord[]) => {
      connections = next;
    },
  });
}
