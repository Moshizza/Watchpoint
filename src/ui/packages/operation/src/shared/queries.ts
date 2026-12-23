import { useInfiniteQuery } from '@tanstack/react-query';
import type { ApiClient } from '@watchpoint/api-client';
import { useApiClient, useApiQuery } from '@watchpoint/api-client/react';
import type { Location, LocalizedName, WpValue } from '@watchpoint/model';
import { keptQuery } from './keptQuery.ts';
import type { DeviceRow } from './names.ts';

export interface SiteInfo {
  product: string;
  version: string;
  siteName: string | null;
  supportedCultures: string[];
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
  return useApiQuery<Page<Location>>('/api/v1/locations', { query: { limit: 500 } });
}

/** `GET /devices?text=` for the global search; disabled below two characters. */
export function useDeviceSearch(text: string) {
  return useApiQuery<Page<DeviceRow>>(
    '/api/v1/devices',
    { query: { text, limit: 8 } },
    { enabled: text.trim().length >= 2 },
  );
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
  return useApiQuery<Page<ServerRow>>('/api/v1/servers', { query: { limit: 500 } });
}

export interface ConnectionRow {
  id: string;
  name: string | LocalizedName | null;
}

/** `GET /connections` (needs a configuration permission; operators without it see servers without connection names). */
export function useConnections() {
  return useApiQuery<Page<ConnectionRow>>('/api/v1/connections', { query: { limit: 500 } }, { retry: false });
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

/** One page of `GET /devices` (also used for lazy children of the server tree). */
export function fetchDevices(api: ApiClient, query: DeviceListQuery, extra: Record<string, string> = {}) {
  return api.request('GET', `/api/v1/devices?${deviceQueryString(query, extra)}`) as Promise<Page<DeviceRow>>;
}

/** The device list with cursor paging; filters map to API query parameters. */
export function useDeviceList(query: DeviceListQuery, pageSize = 100) {
  const api = useApiClient();
  return useInfiniteQuery({
    queryKey: ['/api/v1/devices', 'list', query, pageSize],
    initialPageParam: '',
    queryFn: ({ pageParam }) =>
      fetchDevices(api, query, { limit: String(pageSize), ...(pageParam ? { cursor: pageParam } : {}) }),
    getNextPageParam: (last) => last.nextCursor ?? undefined,
  });
}

/** Full device record from `GET /devices/{id}` (404 → registry.device.not_found). */
export interface DeviceDetail extends DeviceRow {
  tags: string[];
  attributes: Record<string, WpValue>;
  customFields: Record<string, WpValue>;
}

export function useDevice(id: string) {
  return keptQuery(
    useApiQuery<DeviceDetail>('/api/v1/devices/{id}', { path: { id } }, { retry: false, enabled: id !== '' }),
  );
}

export interface LastEvent {
  time: string;
  severity: string;
}

/** REST state of a device; the live stream carries everything but `lastEvents`. */
export function useDeviceRestState(id: string) {
  return useApiQuery<{ lastEvents?: Record<string, LastEvent> }>(
    '/api/v1/devices/{id}/state',
    { path: { id } },
    { retry: false },
  );
}

export interface DeviceLink {
  id: string;
  kind: string;
  fromId: string;
  toId: string;
}

export function useDeviceLinks(id: string) {
  return useApiQuery<Page<DeviceLink>>('/api/v1/devices/{id}/links', { path: { id } }, { retry: false });
}
