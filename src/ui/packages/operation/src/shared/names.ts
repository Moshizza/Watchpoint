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

/** Text from the `types` bundle by key, or `fallback` when the bundle has no translation. */
export function useTypesText(): (key: string, fallback: string) => string {
  const t = useT('types');
  return (key, fallback) => {
    const text = t(key);
    return text === key || text.startsWith('⟦') ? fallback : text;
  };
}

/** Translates a device type id through the `types` bundle (`types.<id>.name`), else shows the id. */
export function useTypeName(): (typeId: string) => string {
  const text = useTypesText();
  return (typeId) => text(`types.${typeId}.name`, typeId);
}

/** Splits a state property path `<capabilityId>.<propertyId>` (capability ids contain dots). */
export function splitPropertyPath(path: string): { capabilityId: string; propertyId: string } {
  const at = path.lastIndexOf('.');
  return at < 0
    ? { capabilityId: '', propertyId: path }
    : { capabilityId: path.slice(0, at), propertyId: path.slice(at + 1) };
}
