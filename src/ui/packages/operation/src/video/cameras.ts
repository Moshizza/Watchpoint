import { useQueryClient } from '@tanstack/react-query';
import type { ApiClient } from '@watchpoint/api-client';
import { useApiClient } from '@watchpoint/api-client/react';
import { useCallback } from 'react';
import type { DeviceRow } from '../shared/names.ts';
import type { DeviceLink, Page } from '../shared/queries.ts';
import type { TypeDefinition } from '../shared/typeInfo.ts';

/**
 * The cameras a dropped device stands for: itself, or those that view it (REG link `cameraViews`), so that the alarm of a door
 * brings the cameras of the door.
 */
export function useCamerasOf(): (device: string) => Promise<string[]> {
  const api = useApiClient();
  const client = useQueryClient();
  return useCallback(
    async (device) => {
      const read = <T>(path: string) =>
        client.fetchQuery({
          queryKey: [path],
          queryFn: () => (api as Pick<ApiClient, 'request'>).request('GET', path) as Promise<T>,
          staleTime: 60_000,
        });
      const isCamera = async (id: string) => {
        const { type } = await read<DeviceRow>(`/api/v1/devices/${id}`);
        const definition = await read<TypeDefinition>(`/api/v1/types/${type.id}/versions/${type.version}`);
        return 'video' in definition.capabilities;
      };
      if (await isCamera(device)) {
        return [device];
      }
      const links = await read<Page<DeviceLink>>(`/api/v1/devices/${device}/links`);
      const ends = links.items
        .filter((link) => link.kind.toLowerCase() === 'cameraviews')
        .map((link) => (link.fromId === device ? link.toId : link.fromId));
      // One the person does not see is left out.
      const cameras = await Promise.all(ends.map((id) => isCamera(id).catch(() => false)));
      return ends.filter((_, index) => cameras[index]);
    },
    [api, client],
  );
}
