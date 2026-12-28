import {
  useInfiniteQuery,
  useQueries,
  useQueryClient,
  type InfiniteData,
  type UseQueryResult,
} from '@tanstack/react-query';
import type { ApiClient, ApiError } from '@watchpoint/api-client';
import { useApiClient, useApiQuery } from '@watchpoint/api-client/react';
import type { Location, LocalizedName, WpValue } from '@watchpoint/model';
import { useCulture } from '@watchpoint/i18n';
import { useCallback, useMemo } from 'react';
import { keptQueries, keptQuery, type KeptQuery } from './keptQuery.ts';
import { deviceTitle, type DeviceRow } from './names.ts';

export interface SiteInfo {
  product: string;
  version: string;
  siteName: string | null;
  supportedCultures: string[];
  /** Only when true: the web client has no password sign-in here (spec WEB §7). */
  webSsoOnly?: boolean | null;
}

/** `GET /system/info` (anonymous): the site name and supported cultures. */
export function useSiteInfo() {
  return useApiQuery<SiteInfo>('/api/v1/system/info');
}

export interface Page<T> {
  items: T[];
  nextCursor: string | null;
}

/** `GET /locations` (all pages are small enough to load at once; the explorer builds the tree client-side). */
export function useLocations() {
  return keptQuery(useApiQuery<Page<Location>>('/api/v1/locations', { query: { limit: 500 } }));
}

/** `GET /devices?text=` for the global search; disabled below two characters. */
export function useDeviceSearch(text: string) {
  const query = useApiQuery<Page<DeviceRow>>(
    '/api/v1/devices',
    { query: { text, limit: 8 } },
    { enabled: text.trim().length >= 2 },
  );
  return { ...keptQuery(query), isFetching: query.isFetching };
}

export interface ServerRow {
  id: string;
  connectionId: string;
  name: LocalizedName | null;
  displayName: string | LocalizedName | null;
  vendorName: string;
  nativeId: string;
  locationId: string;
  enabled: boolean;
  maintenance: boolean;
}

/** `GET /servers`. */
export function useServers() {
  return keptQuery(useApiQuery<Page<ServerRow>>('/api/v1/servers', { query: { limit: 500 } }));
}

export interface ConnectionRow {
  id: string;
  name: string | LocalizedName | null;
}

/** `GET /connections` (needs a configuration permission; operators without it see servers without connection names). */
export function useConnections() {
  return keptQuery(
    useApiQuery<Page<ConnectionRow>>('/api/v1/connections', { query: { limit: 500 } }, { retry: false }),
  );
}

export interface DeviceListQuery {
  location?: string;
  server?: string;
  parent?: string;
  roots?: boolean;
  text?: string;
  category?: string;
  type?: string;
  tag?: string;
  maintenance?: boolean;
  enabled?: boolean;
  sort?: string;
}

export function deviceQueryString(query: DeviceListQuery, extra: Record<string, string> = {}): string {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries({ ...query, ...extra })) {
    if (value !== undefined && value !== '') {
      params.set(key, String(value));
    }
  }
  return params.toString();
}

/** One page of `GET /devices`. */
function fetchDevices(api: ApiClient, query: DeviceListQuery, extra: Record<string, string> = {}) {
  return api.request('GET', `/api/v1/devices?${deviceQueryString(query, extra)}`) as Promise<Page<DeviceRow>>;
}

/** The device list with cursor paging; filters map to API query parameters. */
export function useDeviceList(query: DeviceListQuery, pageSize = 100) {
  const api = useApiClient();
  const list = useInfiniteQuery<Page<DeviceRow>, ApiError, InfiniteData<Page<DeviceRow>>, unknown[], string>({
    queryKey: ['/api/v1/devices', 'list', query, pageSize],
    initialPageParam: '',
    queryFn: ({ pageParam }) =>
      fetchDevices(api, query, { limit: String(pageSize), ...(pageParam ? { cursor: pageParam } : {}) }),
    getNextPageParam: (last) => last.nextCursor ?? undefined,
  });
  const kept = keptQuery<InfiniteData<Page<DeviceRow>>>(list);
  return {
    ...kept,
    isFetching: list.isFetching,
    // A list that was taken off the screen has no next page to offer.
    hasNextPage: kept.data !== undefined && list.hasNextPage,
    fetchNextPage: list.fetchNextPage,
  };
}

/** The devices directly below servers and devices (the open nodes of the server tree), in the order of `queries`. */
export function useDeviceChildren(queries: readonly DeviceListQuery[]): KeptQuery<Page<DeviceRow>>[] {
  const api = useApiClient();
  return useQueries({
    queries: queries.map((query) => ({
      queryKey: ['/api/v1/devices', 'children', query],
      queryFn: () => fetchDevices(api, query, { limit: '200' }),
    })),
    combine: keptQueries<Page<DeviceRow>>,
  });
}

/** Full device record from `GET /devices/{id}` (404 → registry.device.not_found). */
export interface DeviceDetail extends DeviceRow {
  tags: string[];
  attributes: Record<string, WpValue>;
  customFields: Record<string, WpValue>;
}

/** The definition of a custom field of devices (`GET /custom-fields`, REG §4). */
export interface CustomFieldDefinition {
  key: string;
  label: LocalizedName;
}

/** The custom fields the site defines for devices: their names, for the values of a device. */
export function useDeviceCustomFields(enabled: boolean) {
  return useApiQuery<Page<CustomFieldDefinition>>(
    '/api/v1/custom-fields',
    { query: { target: 'device' } },
    { enabled, staleTime: 60_000 },
  );
}

export function useDevice(id: string) {
  return keptQuery(
    useApiQuery<DeviceDetail>('/api/v1/devices/{id}', { path: { id } }, { retry: false, enabled: id !== '' }),
  );
}

/** The most ids one `GET /devices?id=` takes (REG §11). */
const MAX_DEVICE_IDS = 100;

/** One device read waiting for its block; `null` when the caller cannot read the device. */
interface DeviceRead {
  promise: Promise<DeviceRow | null>;
  resolve(device: DeviceRow | null): void;
  reject(error: unknown): void;
}

function deviceRead(): DeviceRead {
  let resolve!: DeviceRead['resolve'];
  let reject!: DeviceRead['reject'];
  const promise = new Promise<DeviceRow | null>((ok, fail) => {
    resolve = ok;
    reject = fail;
  });
  return { promise, resolve, reject };
}

/** Device reads of one tick, gathered into blocks. Per client, so two sites never share a block. */
const waiting = new WeakMap<ApiClient, Map<string, DeviceRead>>();

function readDevice(api: ApiClient, id: string): Promise<DeviceRow | null> {
  let batch = waiting.get(api);
  if (batch === undefined) {
    const gathered = new Map<string, DeviceRead>();
    waiting.set(api, (batch = gathered));
    queueMicrotask(() => {
      waiting.delete(api);
      const entries = [...gathered];
      for (let start = 0; start < entries.length; start += MAX_DEVICE_IDS) {
        void readBlock(api, entries.slice(start, start + MAX_DEVICE_IDS));
      }
    });
  }
  const pending = batch.get(id) ?? deviceRead();
  batch.set(id, pending);
  return pending.promise;
}

async function readBlock(api: ApiClient, block: [string, DeviceRead][]) {
  try {
    const get = api.GET as unknown as (p: string, init: unknown) => Promise<{ data: unknown }>;
    const query = { id: block.map(([id]) => id), limit: MAX_DEVICE_IDS };
    const page = (await get('/api/v1/devices', { params: { query } })).data as Page<DeviceRow>;
    const found = new Map(page.items.map((device) => [device.id, device]));
    for (const [id, pending] of block) {
      pending.resolve(found.get(id) ?? null);
    }
  } catch (error) {
    for (const [, pending] of block) {
      pending.reject(error);
    }
  }
}

/**
 * The devices with these ids, by id; `data` is null for a device the caller cannot read. Read in blocks, only for ids not
 * in the query cache yet (also not as a device page's own read).
 */
export function useDeviceReads(ids: readonly string[]): ReadonlyMap<string, KeptQuery<DeviceRow | null>> {
  const api = useApiClient();
  const client = useQueryClient();
  const key = [...new Set(ids)].sort().join(',');
  const sorted = useMemo(() => (key === '' ? [] : key.split(',')), [key]);
  const combine = useCallback(
    (results: UseQueryResult<DeviceRow | null>[]) =>
      new Map(keptQueries(results).map((read, index) => [sorted[index] ?? '', read])),
    [sorted],
  );
  return useQueries({
    queries: sorted.map((id) => ({
      queryKey: ['deviceName', id],
      queryFn: () => readDevice(api, id),
      initialData: () => client.getQueryData<DeviceRow>(['/api/v1/devices/{id}', { path: { id } }]),
      retry: false,
      staleTime: 300_000,
    })),
    combine,
  });
}

/** Display names of the devices with these ids; undefined while loading and for a device the caller cannot read. */
export function useDeviceNames(ids: readonly string[]): (id: string) => string | undefined {
  const { culture } = useCulture();
  const devices = useDeviceReads(ids);
  return useCallback(
    (id: string) => {
      const device = devices.get(id)?.data;
      return device ? deviceTitle(device, culture) : undefined;
    },
    [devices, culture],
  );
}

export interface LastEvent {
  time: string;
  severity: string;
}

/** REST state of a device; the live stream carries everything but `lastEvents`. */
export function useDeviceRestState(id: string) {
  return keptQuery(
    useApiQuery<{ lastEvents?: Record<string, LastEvent> }>(
      '/api/v1/devices/{id}/state',
      { path: { id } },
      { retry: false },
    ),
  );
}

export interface DeviceLink {
  id: string;
  kind: string;
  from: string;
  to: string;
}

export function useDeviceLinks(id: string) {
  return keptQuery(useApiQuery<Page<DeviceLink>>('/api/v1/devices/{id}/links', { path: { id } }, { retry: false }));
}
