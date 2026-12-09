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
