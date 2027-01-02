import type { LocationRecord } from '../registry/registryApi.ts';
import type { DiscoveredRecord, ImportOverride, Inventory, Reconciliation } from './integrationsApi.ts';

/** `importable`: new or ignored; `registered`: already a device; `unknownType`: this server has no such type. */
export type ItemStatus = 'importable' | 'registered' | 'unknownType';

export interface ReviewItem {
  nativeId: string;
  name: string;
  typeId: string;
  kind: 'server' | 'device';
  status: ItemStatus;
  /** The item above: the parent device, else the server; undefined for a server. */
  above: string | undefined;
  depth: number;
  /** Where the system says an importable device is: a name, shown to the person, who decides. */
  suggested?: string;
}

const typeUnknown = 'irt.inventory.type_unknown';

/**
 * What a discovery found, as a tree in display order. The registry's list says what can be imported; the inventory of
 * the job (when there is one) adds what the list leaves out: devices that exist already and devices of unknown types.
 */
export function reviewItems(
  discovered: readonly DiscoveredRecord[],
  inventory?: Inventory,
  reconciliation?: Reconciliation,
): ReviewItem[] {
  const records = new Map(discovered.map((record) => [record.nativeId, record]));
  const unknown = new Set(
    (reconciliation?.warnings ?? []).filter((w) => w.code === typeUnknown).map((warning) => warning.nativeId),
  );
  const statusOf = (nativeId: string): ItemStatus => {
    const record = records.get(nativeId);
    return unknown.has(nativeId)
      ? 'unknownType'
      : record !== undefined && record.status !== 'imported'
        ? 'importable'
        : 'registered';
  };
  interface Entry {
    name: string;
    typeId: string;
    server: string;
    parent: string | null;
  }
  const devices = new Map<string, Entry>();
  for (const device of inventory?.devices ?? []) {
    devices.set(device.nativeId, {
      name: device.vendorName,
      typeId: device.typeId,
      server: device.serverNativeId,
      parent: device.parentNativeId ?? null,
    });
  }
  for (const record of discovered) {
    if (record.kind !== 'server' && !devices.has(record.nativeId)) {
      devices.set(record.nativeId, {
        name: record.vendorName,
        typeId: record.type.id,
        server: record.serverNativeId,
        parent: record.parentNativeId,
      });
    }
  }
  const servers = new Map((inventory?.servers ?? []).map((server) => [server.nativeId, server]));
  const childrenOf = new Map<string, string[]>();
  for (const [id, device] of devices) {
    // Device and server native ids are separate spaces: prefix the keys.
    const above =
      device.parent !== null && device.parent !== id && devices.has(device.parent)
        ? `d:${device.parent}`
        : `s:${device.server}`;
    const list = childrenOf.get(above);
    if (list === undefined) {
      childrenOf.set(above, [id]);
    } else {
      list.push(id);
    }
  }
  const items: ReviewItem[] = [];
  const seen = new Set<string>();
  const visit = (root: string, rootAbove: string | undefined, rootDepth: number) => {
    // Iterative: a chain of parents may be long.
    const stack: { id: string; above: string | undefined; depth: number }[] = [
      { id: root, above: rootAbove, depth: rootDepth },
    ];
    for (let next = stack.pop(); next !== undefined; next = stack.pop()) {
      const device = devices.get(next.id);
      if (device === undefined || seen.has(next.id)) {
        continue;
      }
      seen.add(next.id);
      const suggested = records.get(next.id)?.vendorAttributes?.['suggestedLocation']?.v;
      items.push({
        nativeId: next.id,
        name: device.name,
        typeId: device.typeId,
        kind: 'device',
        status: statusOf(next.id),
        above: next.above,
        depth: next.depth,
        ...(typeof suggested === 'string' && suggested.trim() !== '' && statusOf(next.id) === 'importable'
          ? { suggested: suggested.trim() }
          : {}),
      });
      const { id, depth } = next;
      stack.push(
        ...[...(childrenOf.get(`d:${id}`) ?? [])]
          .reverse()
          .map((child) => ({ id: child, above: id, depth: depth + 1 })),
      );
    }
  };
  for (const server of new Set([...servers.keys(), ...[...devices.values()].map((device) => device.server)])) {
    const known = servers.get(server);
    items.push({
      nativeId: server,
      name: known?.vendorName ?? server,
      typeId: known?.typeId ?? '',
      kind: 'server',
      status: unknown.has(server) && !devices.has(server) ? 'unknownType' : 'registered',
      above: undefined,
      depth: 0,
    });
    for (const id of childrenOf.get(`s:${server}`) ?? []) {
      visit(id, undefined, 1);
    }
  }
  // Parents in a circle reach no server: still shown, and importable.
  for (const id of devices.keys()) {
    visit(id, undefined, 1);
  }
  return items;
}

/** The importable devices at or under a row of the tree. */
export function subtree(items: readonly ReviewItem[], index: number): string[] {
  const root = items[index];
  if (root === undefined) {
    return [];
  }
  const ids: string[] = [];
  for (let i = index; i < items.length; i += 1) {
    const item = items[i];
    if (item === undefined || (i > index && item.depth <= root.depth)) {
      break;
    }
    if (item.kind === 'device' && item.status === 'importable') {
      ids.push(item.nativeId);
    }
  }
  return ids;
}

/**
 * The location with a name, in any language and whatever the case; undefined when there is none or more than one: then only a
 * person can know which is meant.
 */
export function locationNamed(name: string, locations: readonly LocationRecord[]): string | undefined {
  const plain = (text: string) => text.trim().toLocaleLowerCase();
  const wanted = plain(name);
  const found = locations.filter((location) =>
    [location.name.default, ...Object.values(location.name.translations ?? {})].some((text) => plain(text) === wanted),
  );
  return found.length === 1 ? found[0]?.id : undefined;
}

/**
 * Where a device will be placed (REG §9): its own choice, else with its parent, else the default location.
 * `parent`: with a parent that is registered already, wherever that is.
 */
export function proposedLocation(
  nativeId: string,
  items: ReadonlyMap<string, ReviewItem>,
  selected: ReadonlySet<string>,
  overrides: Readonly<Record<string, ImportOverride>>,
  defaultLocation: string,
): string | 'parent' {
  const visited = new Set<string>();
  let current: string | undefined = nativeId;
  while (current !== undefined && !visited.has(current)) {
    visited.add(current);
    const own: string | undefined = overrides[current]?.locationId;
    if (own !== undefined) {
      return own;
    }
    const above: string | undefined = items.get(current)?.above;
    const parent: ReviewItem | undefined = above === undefined ? undefined : items.get(above);
    if (parent?.status === 'registered') {
      return 'parent';
    }
    current = parent !== undefined && selected.has(parent.nativeId) ? parent.nativeId : undefined;
  }
  return defaultLocation;
}
