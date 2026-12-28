import type { ApiAnswer, ApiClient, DownloadedFile } from '@watchpoint/api-client';
import { ifMatch, type LocalizedName, type Problem } from '../shared/configApi.ts';
import { uploadFile } from '../shared/uploadFile.ts';

/** A typed value of the registry (`WpValue`, MDL §3): attributes and custom fields. */
export type RegistryValue = string | number | boolean | null | Record<string, unknown> | unknown[];

/** `GET /devices` and `GET /devices/{id}` (REG §11, `DeviceDto`). */
export interface DeviceRecord {
  id: string;
  type: { id: string; version: string };
  serverId: string;
  parentId: string | null;
  nativeId: string;
  name: LocalizedName | null;
  vendorName: string;
  displayName: string;
  locationId: string;
  tags: string[];
  attributes: Record<string, RegistryValue>;
  customFields: Record<string, RegistryValue>;
  geometry: DeviceGeometry | null;
  enabled: boolean;
  maintenance: boolean;
  orphaned: boolean;
  createdAt: string;
  version: number;
}

/** Where a device is and what it looks at (REG §4): every member is optional, latitude and longitude only together. */
export interface DeviceGeometry {
  latitude?: number | null;
  longitude?: number | null;
  azimuth?: number | null;
  fieldOfView?: number | null;
  range?: number | null;
}

/** `GET /locations` (REG `Location`). */
/** Where a place is: both or none. */
export interface Coordinates {
  latitude?: number | null;
  longitude?: number | null;
}

export interface SiteRecord {
  id: string;
  name: LocalizedName;
  defaultTimezone: string;
  address?: string | null;
  coordinates?: Coordinates | null;
  version: number;
}

export interface LocationRecord {
  id: string;
  parentId: string | null;
  name: LocalizedName;
  kind: string;
  path: string;
  depth: number;
  tz: string | null;
  address: string | null;
  /** The location's own; without: those of the nearest location around it, then the site's (REG §4). */
  coordinates?: Coordinates | null;
  /** By key; only in the configuration view. */
  customFields?: Record<string, RegistryValue> | null;
  sortOrder: number;
  version: number;
}

/** `GET /tags` (REG `Tag`). */
export interface TagRecord {
  id: string;
  familyId: string;
  key: string;
  name: LocalizedName;
  color: string | null;
  version: number;
}

/** `GET /tag-families` (REG `TagFamily`). */
export interface TagFamilyRecord {
  id: string;
  key: string;
  name: LocalizedName;
  color: string | null;
  cardinality: string;
  version: number;
}

/** Kinds of a custom field (REG `CustomFieldKind`). */
export type CustomFieldKind = 'string' | 'int' | 'decimal' | 'bool' | 'date' | 'enum';

/** `GET /custom-fields` (REG `CustomFieldDefinition`). */
export interface CustomFieldRecord {
  id: string;
  target: 'device' | 'location' | 'server';
  key: string;
  label: LocalizedName;
  kind: CustomFieldKind;
  required: boolean;
  options: string[];
  version: number;
}

/** `GET /devices/{id}/links` (REG `DeviceLink`). */
export interface LinkRecord {
  id: string;
  kind: string;
  from: string;
  to: string;
  version: number;
}

/** `GET /servers` (REG `ServerDto`). */
export interface ServerRecord {
  id: string;
  displayName: string | LocalizedName | null;
  vendorName: string;
  nativeId: string;
  locationId: string;
}

export interface RegistryPage<T> {
  items: T[];
  nextCursor: string | null;
}

/** Filters of the devices grid, sent as the REG query parameters (`BindDeviceQuery`, REG §11). */
export interface DeviceFilters {
  text?: string;
  location?: string;
  server?: string;
  type?: string;
  category?: string;
  /** Of devices whose type has it, e.g. `video`. */
  capability?: string;
  tag?: string;
  enabled?: boolean;
  maintenance?: boolean;
  orphaned?: boolean;
  /** `name`, `type`, `location`, `createdAt`; `-` first for descending. */
  sort?: string;
}

/** Largest REG page (`PageRequest.MaxLimit`). */
export const maxPageSize = 1000;

/** The query string of the devices grid: only the filters that are set, then paging. */
export function deviceSearch(filters: DeviceFilters, paging: { limit?: number; cursor?: string } = {}): string {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries({ ...filters, ...paging })) {
    if (value !== undefined && value !== '') {
      params.set(key, String(value));
    }
  }
  return params.toString();
}

/** CFG tabular formats (`GET/POST /config/tables/{type}?format=`). */
export type TableFormat = 'csv' | 'xlsx';

/** `POST /config/tables/{type}` answer (`TableImportDto`). */
export interface TableImport {
  rows: number;
  creates: number;
  updates: number;
  problems: { row: number; problem: Problem }[];
  draft: string | null;
}

/** `POST /config/import` answer (`ImportReportDto`). */
export interface BundleImport {
  items: {
    source: { type: string; id: string };
    target: { type: string; id: string };
    action: string;
    conflict: boolean;
  }[];
  creates: number;
  updates: number;
  unchanged: number;
  conflicts: number;
  /** Files stored, or that would be. */
  files?: number;
  unmappedReferences: Problem[];
  draft: string | null;
}

/** What is imported: the JSON of a bundle, or the uploaded ZIP of one with files (CFG §10.1). */
export type BundleSource = { bundle: unknown } | { file: string };

const enc = encodeURIComponent;

/** The registry (REG §11) and the CFG import/export endpoints (CFG §10) the registry editors use. */
export function registryApi(api: ApiClient) {
  const get = async <T>(path: string): Promise<T> => (await api.send<T>('GET', path)).body;
  return {
    devices: (filters: DeviceFilters, paging: { limit?: number; cursor?: string } = {}) =>
      get<RegistryPage<DeviceRecord>>(`/api/v1/devices?${deviceSearch(filters, paging)}`),
    /**
     * Counts the devices matching `filters` by paging `GET /devices` (REG pages carry no total): up to `maxPages`
     * pages of 1,000; `more` when the count stopped there.
     */
    countDevices: async (filters: DeviceFilters, maxPages = 20): Promise<{ count: number; more: boolean }> => {
      let count = 0;
      let cursor: string | null = null;
      for (let page = 0; page < maxPages; page += 1) {
        const answer: RegistryPage<DeviceRecord> = await get<RegistryPage<DeviceRecord>>(
          `/api/v1/devices?${deviceSearch(filters, { limit: maxPageSize, ...(cursor === null ? {} : { cursor }) })}`,
        );
        count += answer.items.length;
        cursor = answer.nextCursor;
        if (cursor === null) {
          return { count, more: false };
        }
      }
      return { count, more: true };
    },
    /** Every device matching `filters` (paging through `GET /devices`), at most `limit`. */
    allDevices: async (filters: DeviceFilters, limit: number): Promise<DeviceRecord[]> => {
      const found: DeviceRecord[] = [];
      let cursor: string | null = null;
      do {
        const answer: RegistryPage<DeviceRecord> = await get<RegistryPage<DeviceRecord>>(
          `/api/v1/devices?${deviceSearch(filters, { limit: maxPageSize, ...(cursor === null ? {} : { cursor }) })}`,
        );
        found.push(...answer.items);
        cursor = answer.nextCursor;
      } while (cursor !== null && found.length < limit);
      return found.slice(0, limit);
    },
    /** The first devices that `wanted` keeps, at most `limit`; `more` when there may be others after them. */
    firstDevices: async (
      filters: DeviceFilters,
      limit: number,
      wanted: (device: DeviceRecord) => boolean,
    ): Promise<{ devices: DeviceRecord[]; more: boolean }> => {
      const found: DeviceRecord[] = [];
      let cursor: string | null = null;
      do {
        const answer: RegistryPage<DeviceRecord> = await get<RegistryPage<DeviceRecord>>(
          `/api/v1/devices?${deviceSearch(filters, { limit: maxPageSize, ...(cursor === null ? {} : { cursor }) })}`,
        );
        found.push(...answer.items.filter(wanted));
        cursor = answer.nextCursor;
      } while (cursor !== null && found.length < limit);
      return { devices: found.slice(0, limit), more: cursor !== null || found.length > limit };
    },
    device: (id: string) => get<DeviceRecord>(`/api/v1/devices/${enc(id)}`),
    /** Quick edit (JSON merge patch, REG §11): `200`, or `202 { draftId }` when approval is required. */
    /** The device type's definition (MDL `GET /types/{id}/versions/{version}`): its attribute schema. */
    typeDefinition: (type: { id: string; version: string | number }) =>
      get<{ attributes?: unknown }>(`/api/v1/types/${enc(type.id)}/versions/${enc(String(type.version))}`),
    patchDevice: (id: string, patch: Record<string, unknown>, version: number): Promise<ApiAnswer> =>
      api.send('PATCH', `/api/v1/devices/${enc(id)}`, { body: patch, headers: ifMatch(version) }),
    /** What stands under a device: a reader under its door. */
    children: (id: string) =>
      get<RegistryPage<DeviceRecord>>(`/api/v1/devices/${enc(id)}/children?limit=${maxPageSize}`),
    links: (id: string) => get<RegistryPage<LinkRecord>>(`/api/v1/devices/${enc(id)}/links?view=configuration`),
    site: () => get<SiteRecord>('/api/v1/site'),
    locations: () => get<RegistryPage<LocationRecord>>(`/api/v1/locations?limit=${maxPageSize}&view=configuration`),
    location: async (id: string) =>
      (await get<{ location: LocationRecord }>(`/api/v1/locations/${enc(id)}?view=configuration`)).location,
    tags: () => get<RegistryPage<TagRecord>>(`/api/v1/tags?limit=${maxPageSize}&view=configuration`),
    tagFamilies: () =>
      get<RegistryPage<TagFamilyRecord>>(`/api/v1/tag-families?limit=${maxPageSize}&view=configuration`),
    customFields: () => get<RegistryPage<CustomFieldRecord>>('/api/v1/custom-fields?view=configuration'),
    servers: () => get<RegistryPage<ServerRecord>>(`/api/v1/servers?limit=${maxPageSize}&view=configuration`),
    exportTable: (type: string, format: TableFormat, culture: string): Promise<DownloadedFile> =>
      api.download('GET', `/api/v1/config/tables/${enc(type)}?format=${format}&culture=${enc(culture)}`),
    importTable: async (type: string, format: TableFormat, file: Blob, dryRun: boolean) =>
      (
        await api.send<TableImport>('POST', `/api/v1/config/tables/${enc(type)}?format=${format}&dryRun=${dryRun}`, {
          body: file,
        })
      ).body,
    exportBundle: (objects: { type: string; id: string }[], includeDependencies: boolean): Promise<DownloadedFile> =>
      api.download('POST', '/api/v1/config/export', { body: { objects, includeDependencies } }),
    /** The ZIP of a bundle with files; the answer is what {@link importBundle} takes. */
    uploadBundle: async (
      file: File,
      onProgress: (part: number) => void,
      signal: AbortSignal,
    ): Promise<BundleSource> => ({
      file: await uploadFile(
        api,
        { content: file, name: file.name, category: 'config.import', contentType: 'application/zip' },
        onProgress,
        signal,
      ),
    }),
    importBundle: async (source: BundleSource, dryRun: boolean) =>
      (await api.send<BundleImport>('POST', '/api/v1/config/import', { body: { ...source, dryRun } })).body,
  };
}

export type RegistryApi = ReturnType<typeof registryApi>;
