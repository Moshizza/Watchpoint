import type { DeviceRow } from '../shared/names.ts';

export const loc = (id: string, parentId: string | null, name: string, sortOrder = 0) => ({
  id,
  parentId,
  name: { default: name, translations: {} },
  kind: 'building',
  path: id,
  depth: parentId === null ? 0 : 1,
  tz: null,
  address: null,
  notes: null,
  sortOrder,
  version: 1,
});

export const device = (id: string, name: string, extra: Partial<DeviceRow> = {}): DeviceRow => ({
  id,
  type: { id: 'door.sensor', version: '1.0.0' },
  serverId: 'srv-1',
  parentId: null,
  nativeId: `n-${id}`,
  name: null,
  displayName: name,
  vendorName: '',
  locationId: 'loc-b',
  enabled: true,
  maintenance: false,
  orphaned: false,
  ...extra,
});

/** A decoded live device state, as the live client delivers it. */
export const liveState = (id: string, overall: string, extra: Record<string, unknown> = {}) => ({
  id,
  displayName: null,
  kind: 'device',
  typeId: 'door.sensor',
  typeVersion: '1',
  overall,
  underlying: overall,
  cause: null,
  serverUnavailable: false,
  health: { connectivity: 'online', faults: [], reason: null, lastContact: null, since: null },
  properties: {
    'door.position': {
      value: { k: 'enum', v: 'open' },
      quality: 'good',
      sourceTime: null,
      receivedTime: null,
      lastSeen: null,
      sequence: 1,
    },
  },
  sequence: 1,
  updatedAt: new Date().toISOString(),
  ...extra,
});
