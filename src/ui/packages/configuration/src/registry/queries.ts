import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { useCulture } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { useMemo } from 'react';
import { nameText, type LocalizedName } from '../shared/configApi.ts';
import { registryApi, type DeviceFilters, type LocationRecord } from './registryApi.ts';

/** The registry API over the shell's client. */
export function useRegistryApi() {
  const { api } = useOperation();
  return useMemo(() => registryApi(api), [api]);
}

export const registryKeys = {
  devices: (filters: DeviceFilters, pageSize: number) => ['registry', 'devices', filters, pageSize] as const,
  device: (id: string) => ['registry', 'device', id] as const,
  links: (id: string) => ['registry', 'links', id] as const,
  site: ['registry', 'site'] as const,
  locations: ['registry', 'locations'] as const,
  tags: ['registry', 'tags'] as const,
  tagFamilies: ['registry', 'tagFamilies'] as const,
  customFields: ['registry', 'customFields'] as const,
  servers: ['registry', 'servers'] as const,
  type: (id: string, version: string | number) => ['registry', 'type', id, String(version)] as const,
};

/** Devices with server-side filters and cursor paging (UIF-U-051). */
export function useDevicePages(filters: DeviceFilters, pageSize = 200) {
  const registry = useRegistryApi();
  return useInfiniteQuery({
    queryKey: registryKeys.devices(filters, pageSize),
    initialPageParam: '',
    queryFn: ({ pageParam }) =>
      registry.devices(filters, { limit: pageSize, ...(pageParam === '' ? {} : { cursor: pageParam }) }),
    getNextPageParam: (last) => last.nextCursor ?? undefined,
  });
}

export function useDeviceRecord(id: string) {
  const registry = useRegistryApi();
  return useQuery({ queryKey: registryKeys.device(id), queryFn: () => registry.device(id), enabled: id !== '' });
}

/** The attribute schema of a device type; `null` when the type cannot be read (the form then follows the values). */
export function useAttributeSchema(type: { id: string; version: string | number } | undefined) {
  const registry = useRegistryApi();
  return useQuery({
    queryKey: registryKeys.type(type?.id ?? '', type?.version ?? ''),
    queryFn: async () => {
      try {
        return (await registry.typeDefinition(type ?? { id: '', version: '' })).attributes ?? null;
      } catch {
        return null;
      }
    },
    enabled: type !== undefined,
    staleTime: Infinity,
  });
}

export function useSiteRecord() {
  const registry = useRegistryApi();
  return useQuery({ queryKey: registryKeys.site, queryFn: () => registry.site() });
}

export function useLocationRecords() {
  const registry = useRegistryApi();
  return useQuery({ queryKey: registryKeys.locations, queryFn: async () => (await registry.locations()).items });
}

export function useTagRecords() {
  const registry = useRegistryApi();
  return useQuery({ queryKey: registryKeys.tags, queryFn: async () => (await registry.tags()).items });
}

export function useTagFamilies() {
  const registry = useRegistryApi();
  return useQuery({ queryKey: registryKeys.tagFamilies, queryFn: async () => (await registry.tagFamilies()).items });
}

/** What can carry the values of a custom field today (nothing carries those of server fields yet). */
export const customFieldTargets = ['device', 'location'] as const;
export type CustomFieldTarget = (typeof customFieldTargets)[number];

/** The custom fields of devices and locations (REG §4), or of one of them, ordered by target and key. */
export function useCustomFields(target?: CustomFieldTarget) {
  const registry = useRegistryApi();
  return useQuery({
    queryKey: registryKeys.customFields,
    queryFn: async () => (await registry.customFields()).items,
    select: (fields) =>
      fields.filter((field) => (target === undefined ? field.target !== 'server' : field.target === target)),
  });
}

export function useServerRecords() {
  const registry = useRegistryApi();
  return useQuery({ queryKey: registryKeys.servers, queryFn: async () => (await registry.servers()).items });
}

/** The text of a localized name, or of a server-resolved display name. */
export function useNameText(): (name: LocalizedName | string | null | undefined) => string {
  const { culture } = useCulture();
  return (name) =>
    name === null || name === undefined ? '' : typeof name === 'string' ? name : nameText(name, culture);
}

/** Location id → full path text ("Campus › Building A › Lobby"), for pickers and grid cells. */
export function useLocationPaths(): Map<string, string> {
  const locations = useLocationRecords().data;
  const { culture } = useCulture();
  return useMemo(() => {
    const byId = new Map((locations ?? []).map((location) => [location.id, location]));
    const paths = new Map<string, string>();
    const pathOf = (location: LocationRecord, seen: Set<string>): string => {
      const cached = paths.get(location.id);
      if (cached !== undefined) {
        return cached;
      }
      const parent = location.parentId === null ? undefined : byId.get(location.parentId);
      const own = nameText(location.name, culture);
      const full =
        parent === undefined || seen.has(parent.id) ? own : `${pathOf(parent, seen.add(location.id))} › ${own}`;
      paths.set(location.id, full);
      return full;
    };
    for (const location of byId.values()) {
      pathOf(location, new Set());
    }
    return paths;
  }, [locations, culture]);
}
