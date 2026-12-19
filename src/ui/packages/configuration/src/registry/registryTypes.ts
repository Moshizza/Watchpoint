import type { LocalizedName } from '../shared/configApi.ts';
import type { ConfigObjectType, ObjectSchema } from '../shared/objectTypes.ts';
import { registryApi, type DeviceRecord, type LinkRecord, type LocationRecord, type TagRecord } from './registryApi.ts';

/** CFG types of the registry editors (CFG §5, `ModuleObjectTypes.Registry`). */
export const registryTypes = {
  device: 'registry.device',
  location: 'registry.location',
  tag: 'registry.tag',
  link: 'registry.link',
} as const;

/** Location kinds and link kinds as the configuration documents spell them (camelCase, CFG §5). */
export const locationKinds = ['site', 'building', 'floor', 'zone', 'room'] as const;
export const linkKinds = ['cameraViews', 'memberOf', 'controls', 'powers', 'partOf'] as const;

const name = {
  type: 'object',
  required: ['default'],
  properties: { default: { type: 'string', minLength: 1, maxLength: 200 } },
  'x-wp-ui': { custom: true },
} as const;
const uuid = { type: 'string', 'x-wp-ui': { custom: true } } as const;
const tags = { type: 'array', items: { type: 'string' }, 'x-wp-ui': { custom: true } } as const;

/** The schemas of the registry documents (same rules as the server's, CFG §5); typed fields have custom parts. */
export const registrySchemas: Record<'device' | 'location' | 'tag' | 'link', ObjectSchema> = {
  device: {
    type: 'object',
    required: ['type', 'serverId', 'locationId'],
    properties: {
      name,
      type: uuid,
      serverId: uuid,
      parentId: uuid,
      locationId: uuid,
      tags,
      enabled: { type: 'boolean', default: true, 'x-wp-ui': { custom: true } },
      maintenance: { type: 'boolean', default: false, 'x-wp-ui': { custom: true } },
      attributes: { type: 'object', 'x-wp-ui': { custom: true } },
    },
  },
  location: {
    type: 'object',
    required: ['name'],
    properties: {
      name,
      parentId: uuid,
      kind: { type: 'string', enum: [...locationKinds], 'x-wp-ui': { custom: true } },
      timeZone: { type: 'string', maxLength: 64, 'x-wp-ui': { custom: true } },
      address: { type: 'string', maxLength: 500, 'x-wp-ui': { custom: true } },
    },
  },
  tag: {
    type: 'object',
    required: ['key', 'name', 'familyId'],
    properties: {
      key: { type: 'string', pattern: '^[a-z][a-zA-Z0-9]*$', maxLength: 64, 'x-wp-ui': { custom: true } },
      name,
      familyId: uuid,
      color: { type: 'string', pattern: '^#[0-9a-fA-F]{6}$', 'x-wp-ui': { custom: true } },
    },
  },
  link: {
    type: 'object',
    required: ['from', 'to', 'kind'],
    properties: {
      from: uuid,
      to: uuid,
      kind: { type: 'string', enum: [...linkKinds], 'x-wp-ui': { custom: true } },
    },
  },
};

const withName = (content: Record<string, unknown>, value: LocalizedName | null | undefined) =>
  value === null || value === undefined ? content : { ...content, name: value };

/** The `registry.device` document of a device (what CFG's `RegistryDocuments.Device` gives). */
export function deviceDocument(device: DeviceRecord): Record<string, unknown> {
  return withName(
    {
      type: `${device.type.id}@${device.type.version}`,
      serverId: device.serverId,
      ...(device.parentId === null ? {} : { parentId: device.parentId }),
      locationId: device.locationId,
      tags: device.tags,
      enabled: device.enabled,
      maintenance: device.maintenance,
      attributes: device.attributes,
    },
    device.name,
  );
}

/** The `registry.location` document of a location. */
export function locationDocument(location: LocationRecord): Record<string, unknown> {
  return {
    name: location.name,
    kind: location.kind.charAt(0).toLowerCase() + location.kind.slice(1),
    ...(location.parentId === null ? {} : { parentId: location.parentId }),
    ...(location.tz === null ? {} : { timeZone: location.tz }),
    ...(location.address === null ? {} : { address: location.address }),
  };
}

/** The `registry.tag` document of a tag. */
export function tagDocument(tag: TagRecord): Record<string, unknown> {
  return {
    key: tag.key,
    name: tag.name,
    familyId: tag.familyId,
    ...(tag.color === null ? {} : { color: tag.color }),
  };
}

/** The `registry.link` document of a link. */
export function linkDocument(link: LinkRecord): Record<string, unknown> {
  return { from: link.from, to: link.to, kind: link.kind.charAt(0).toLowerCase() + link.kind.slice(1) };
}

/**
 * The JSON merge patch of a device quick edit (REG §11) from its edited document; `live` attributes the document no
 * longer has are removed (`null`).
 */
export function devicePatch(
  content: Record<string, unknown>,
  live: Record<string, unknown> = {},
): Record<string, unknown> {
  const attributes = (content['attributes'] ?? {}) as Record<string, unknown>;
  const removed = Object.keys(live).filter((key) => !(key in attributes));
  return {
    name: content['name'] ?? null,
    locationId: content['locationId'],
    tags: content['tags'] ?? [],
    enabled: content['enabled'] ?? true,
    maintenance: content['maintenance'] ?? false,
    attributes: { ...attributes, ...Object.fromEntries(removed.map((key) => [key, null])) },
  };
}

const nameLabel = (content: Record<string, unknown> | undefined) =>
  (content?.['name'] as LocalizedName | undefined)?.default;

export const deviceObjectType: ConfigObjectType = {
  type: registryTypes.device,
  labelKey: 'config.registry.types.device',
  route: (id) => `/config/devices/${id}`,
  read: async (api, id) => {
    const device = await registryApi(api).device(id);
    return { content: deviceDocument(device), version: device.version };
  },
  quickEdit: async (api, id, content, version) => {
    const registry = registryApi(api);
    const live = await registry.device(id);
    return registry.patchDevice(id, devicePatch(content, live.attributes), version);
  },
  schema: registrySchemas.device,
  lockable: true,
  label: nameLabel,
};

export const locationObjectType: ConfigObjectType = {
  type: registryTypes.location,
  labelKey: 'config.registry.types.location',
  route: (id) => `/config/locations/${id}`,
  read: async (api, id) => {
    const location = await registryApi(api).location(id);
    return { content: locationDocument(location), version: location.version };
  },
  schema: registrySchemas.location,
  lockable: true,
  label: nameLabel,
};

export const tagObjectType: ConfigObjectType = {
  type: registryTypes.tag,
  labelKey: 'config.registry.types.tag',
  route: (id) => `/config/tags/${id}`,
  read: async (api, id) => {
    const tag = (await registryApi(api).tags()).items.find((candidate) => candidate.id === id);
    if (tag === undefined) {
      throw new Error(`tag ${id} not found`);
    }
    return { content: tagDocument(tag), version: tag.version };
  },
  schema: registrySchemas.tag,
  label: nameLabel,
};

export const linkObjectType: ConfigObjectType = {
  type: registryTypes.link,
  labelKey: 'config.registry.types.link',
  route: () => '/config/devices',
  read: () => Promise.reject(new Error('links are read through their device')),
  schema: registrySchemas.link,
};

/** The registry types the configuration extension handles (UIF §8). */
export const registryObjectTypes: readonly ConfigObjectType[] = [
  deviceObjectType,
  locationObjectType,
  tagObjectType,
  linkObjectType,
];
