import { useT } from '@watchpoint/i18n';
import { displayName, type LocalizedName } from '@watchpoint/model';

/** The device fields the operation UI reads from the REST list and detail responses. */
export interface DeviceRow {
  id: string;
  type: { id: string; version: number };
  serverId: string;
  parentId: string | null;
  nativeId: string;
  name: LocalizedName | null;
  displayName: string | LocalizedName | null;
  vendorName: string;
  locationId: string;
  enabled: boolean;
  maintenance: boolean;
  orphaned: boolean;
}

/** Name to show for a device: the server-resolved display name, else the localized name, else vendor name / native id. */
export function deviceTitle(
  device: Pick<DeviceRow, 'name' | 'displayName' | 'vendorName' | 'nativeId'>,
  culture: string,
): string {
  if (typeof device.displayName === 'string' && device.displayName !== '') {
    return device.displayName;
  }
  return displayName(
    {
      name: device.name,
      displayName: typeof device.displayName === 'string' ? null : device.displayName,
      vendorName: device.vendorName,
      nativeId: device.nativeId,
    },
    culture,
  );
}

/** Translates a device type id through the `types` bundle (`types.<id>.name`), else shows the id. */
export function useTypeName(): (typeId: string) => string {
  const t = useT('types');
  return (typeId) => {
    const key = `types.${typeId}.name`;
    const text = t(key);
    return text === key || text.startsWith('⟦') ? typeId : text;
  };
}
