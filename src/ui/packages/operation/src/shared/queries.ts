import { useApiQuery } from '@watchpoint/api-client/react';
import type { Location } from '@watchpoint/model';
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
