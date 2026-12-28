import { page, type Handler } from '@watchpoint/operation/testing';
import type { Draft, EntrySummary } from '../shared/configApi.ts';
import type {
  CustomFieldRecord,
  DeviceRecord,
  LinkRecord,
  LocationRecord,
  SiteRecord,
  TagRecord,
} from '../registry/registryApi.ts';
import { customFieldDocument, geometryDocument, siteDocument } from '../registry/registryTypes.ts';
import { draftOf, renderConfig, type ConfigOptions } from './fixtures.tsx';

const n = (text: string) => ({ default: text, translations: {} });

export function location(
  id: string,
  name: string,
  parentId: string | null,
  extra: Partial<LocationRecord> = {},
): LocationRecord {
  return {
    id,
    parentId,
    name: n(name),
    kind: 'Room',
    path: id,
    depth: 0,
    tz: null,
    address: null,
    sortOrder: 0,
    version: 2,
    ...extra,
  };
}

/** campus › building › lobby, campus › store. */
export const locationsData: LocationRecord[] = [
  location('campus', 'Campus', null, { kind: 'Site' }),
  location('bldg', 'Building A', 'campus', { kind: 'Building' }),
  location('lobby', 'Lobby', 'bldg'),
  location('store', 'Store', 'campus', { customFields: { area: { k: 'dec', v: '12.5' } } }),
];

export const tagsData: TagRecord[] = [
  { id: 't-cam', familyId: 'f1', key: 'camera', name: n('Camera'), color: '#ff0000', version: 1 },
  { id: 't-out', familyId: 'f1', key: 'outdoor', name: n('Outdoor'), color: null, version: 4 },
];

const field = (
  key: string,
  name: string,
  kind: CustomFieldRecord['kind'],
  more: Partial<CustomFieldRecord> = {},
): CustomFieldRecord => ({
  id: `cf-${key}`,
  target: 'device',
  key,
  label: n(name),
  kind,
  required: false,
  options: [],
  version: 3,
  ...more,
});

export const customFieldsData: CustomFieldRecord[] = [
  field('area', 'Area', 'decimal', { target: 'location' }),
  field('floor', 'Floor', 'int'),
  field('height', 'Height', 'decimal', { required: true }),
  field('installed', 'Installed on', 'date'),
  field('owner', 'Owner', 'string'),
  field('spare', 'Spare part', 'bool'),
  field('state', 'State', 'enum', { options: ['good', 'worn'] }),
];

export function device(id: string, name: string, extra: Partial<DeviceRecord> = {}): DeviceRecord {
  return {
    id,
    type: { id: 'acme.camera', version: '1.0.0' },
    serverId: 's1',
    parentId: null,
    nativeId: `native-${id}`,
    name: n(name),
    vendorName: `Vendor ${id}`,
    displayName: name,
    locationId: 'lobby',
    tags: [],
    attributes: {},
    customFields: {},
    geometry: null,
    enabled: true,
    maintenance: false,
    orphaned: false,
    createdAt: '2026-12-01T00:00:00Z',
    version: 5,
    ...extra,
  };
}

export const devicesData: DeviceRecord[] = [
  device('d1', 'Camera 1', {
    tags: ['t-cam'],
    attributes: { fps: { k: 'int', v: 25 }, codec: { k: 'str', v: 'h264' } },
  }),
  device('d2', 'Door 2', {
    locationId: 'store',
    tags: ['t-out'],
    attributes: { fps: { k: 'int', v: 30 } },
    orphaned: true,
  }),
  device('d3', 'Camera 3', { locationId: 'bldg', tags: ['t-cam', 't-out'] }),
];

export const linksData: LinkRecord[] = [
  { id: 'k1', kind: 'CameraViews', from: 'd1', to: 'd3', version: 1 },
  { id: 'k2', kind: 'Controls', from: 'd2', to: 'd1', version: 1 },
];

/** Devices matching the REG filters the fake server understands (location subtree, tag, text, flags). */
export function filterDevices(devices: readonly DeviceRecord[], url: URL): DeviceRecord[] {
  const q = url.searchParams;
  const within = (locationId: string, root: string): boolean => {
    let current: string | null = locationId;
    while (current !== null) {
      if (current === root) {
        return true;
      }
      current = locationsData.find((l) => l.id === current)?.parentId ?? null;
    }
    return false;
  };
  return devices.filter(
    (d) =>
      (q.get('location') === null || within(d.locationId, q.get('location') ?? '')) &&
      (q.get('tag') === null || d.tags.includes(q.get('tag') ?? '')) &&
      (q.get('text') === null || d.displayName.toLowerCase().includes((q.get('text') ?? '').toLowerCase())) &&
      (q.get('enabled') === null || String(d.enabled) === q.get('enabled')) &&
      (q.get('orphaned') === null || String(d.orphaned) === q.get('orphaned')),
  );
}

export interface RegistryOptions extends ConfigOptions {
  devices?: DeviceRecord[];
  locations?: LocationRecord[];
  site?: Partial<SiteRecord>;
  /** `allowed` of `GET /users/{id}/effective` (UIF-U-069). */
  scopedEdit?: boolean;
}

/** Entries the fake drafts API stored, in order. */
export type StoredEntry = {
  ref: { type: string; id: string };
  operation: string;
  baseVersion?: number | null;
  content?: unknown;
};

/** Renders the real configuration side with a fake registry: locations, tags, servers, devices, links, drafts entries. */
export async function renderRegistry(options: RegistryOptions = {}) {
  const devices = options.devices ?? devicesData;
  const locations = options.locations ?? locationsData;
  const site: SiteRecord = { id: 'site', name: n('HQ'), defaultTimezone: 'Europe/Paris', version: 2, ...options.site };
  let draft: Draft | undefined = options.draft;
  const stored: StoredEntry[] = [];
  const routes: Record<string, Handler> = {
    'GET /api/v1/site': () => site,
    'GET /api/v1/locations': () => page(locations),
    'GET /api/v1/locations/{id}': ({ params }) => ({
      location: locations.find((l) => l.id === params['id']),
      ancestors: [],
    }),
    'GET /api/v1/tags': () => page(tagsData),
    'GET /api/v1/tag-families': () =>
      page([{ id: 'f1', key: 'kind', name: n('Kind'), color: null, cardinality: 'ZeroOrMore', version: 1 }]),
    'GET /api/v1/custom-fields': () => page(customFieldsData),
    'GET /api/v1/servers': () =>
      page([{ id: 's1', displayName: 'NVR 1', vendorName: 'NVR', nativeId: 'nvr', locationId: 'campus' }]),
    'GET /api/v1/devices': ({ url }) => page(filterDevices(devices, url)),
    'GET /api/v1/devices/{id}': ({ params }) => devices.find((d) => d.id === params['id']) ?? {},
    'GET /api/v1/devices/{id}/links': ({ params }) =>
      page(linksData.filter((k) => k.from === params['id'] || k.to === params['id'])),
    'GET /api/v1/users/{id}/effective': () => ({ allowed: options.scopedEdit ?? true }),
    'GET /api/v1/drafts': () => ({ items: draft === undefined ? [] : [draftSummary(draft)] }),
    'GET /api/v1/drafts/{id}': () => draft ?? {},
    'GET /api/v1/drafts/{id}/objects/{type}/{objectId}': ({ params }) => {
      const id = params['objectId'] ?? '';
      const custom = customFieldsData.find((f) => f.id === id);
      if (custom !== undefined) {
        const document = { ref: { type: params['type'], id }, content: customFieldDocument(custom), version: 3 };
        return { source: 'live', document, liveVersion: 3 };
      }
      if (id === site.id) {
        const document = { ref: { type: params['type'], id }, content: siteDocument(site), version: site.version };
        return { source: 'live', document, liveVersion: site.version };
      }
      const found = devices.find((d) => d.id === id) ?? locations.find((l) => l.id === id);
      return found === undefined
        ? { source: 'missing', document: null, liveVersion: null }
        : {
            source: 'live',
            document: {
              ref: { type: params['type'], id },
              content: documentOf(params['type'] ?? '', found),
              version: found.version,
            },
            liveVersion: found.version,
          };
    },
    'PUT /api/v1/drafts/{id}/entries': ({ body }) => {
      const sent = body as StoredEntry;
      stored.push(sent);
      const current = draft ?? draftOf();
      const entry: EntrySummary = {
        entryId: `e-${stored.length}`,
        ref: sent.ref,
        operation: sent.operation as EntrySummary['operation'],
        baseVersion: sent.baseVersion ?? null,
        updatedAt: '2026-12-18T10:00:00Z',
      };
      draft = {
        ...current,
        entries: [...current.entries.filter((e) => e.ref.id !== sent.ref.id), entry],
        version: current.version + 1,
      };
      return { draft, entry, problems: [] };
    },
    ...options.routes,
  };
  const harness = await renderConfig({ registry: true, ...options, routes });
  return Object.assign(harness, { stored });
}

const draftSummary = (draft: Draft) => ({
  id: draft.id,
  name: draft.name,
  owner: draft.owner,
  status: draft.status,
  entryCount: draft.entries.length,
  errors: draft.errors,
  warnings: draft.warnings,
  updatedAt: draft.updatedAt,
  version: draft.version,
});

function documentOf(type: string, record: DeviceRecord | LocationRecord): Record<string, unknown> {
  if (type === 'registry.device' && 'serverId' in record) {
    return {
      type: `${record.type.id}@${record.type.version}`,
      serverId: record.serverId,
      locationId: record.locationId,
      tags: record.tags,
      enabled: record.enabled,
      maintenance: record.maintenance,
      attributes: record.attributes,
      customFields: record.customFields,
      geometry: geometryDocument(record.geometry),
      ...(record.name === null ? {} : { name: record.name }),
    };
  }
  const l = record as LocationRecord;
  return {
    name: l.name,
    kind: l.kind.toLowerCase(),
    ...(l.parentId === null ? {} : { parentId: l.parentId }),
    ...(l.tz === null ? {} : { timeZone: l.tz }),
    ...(l.address === null ? {} : { address: l.address }),
    coordinates: geometryDocument(l.coordinates),
    customFields: l.customFields ?? {},
  };
}

/** A drag-and-drop data transfer for jsdom (it has none). */
export function dataTransfer() {
  const data = new Map<string, string>();
  return {
    setData: (type: string, value: string) => {
      data.set(type, value);
    },
    getData: (type: string) => data.get(type) ?? '',
    effectAllowed: 'all',
    dropEffect: 'move',
  };
}
