import { useApiQuery } from '@watchpoint/api-client/react';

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
