import type { LocalizedName } from '../shared/configApi.ts';
import type { ConfigObjectType, ObjectSchema } from '../shared/objectTypes.ts';
import {
  registryApi,
  type CustomFieldKind,
  type CustomFieldRecord,
  type Coordinates,
  type DeviceGeometry,
  type DeviceRecord,
  type LinkRecord,
  type LocationRecord,
  type SiteRecord,
  type TagRecord,
} from './registryApi.ts';

/** CFG types of the registry editors (CFG §5, `ModuleObjectTypes.Registry`). */
export const registryTypes = {
  site: 'registry.site',
  device: 'registry.device',
  location: 'registry.location',
  tag: 'registry.tag',
  link: 'registry.link',
  customField: 'registry.customField',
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
export const registrySchemas: Record<'site' | 'device' | 'location' | 'tag' | 'link' | 'customField', ObjectSchema> = {
  site: {
    type: 'object',
    required: ['name'],
    properties: {
      name,
      timeZone: { type: 'string', maxLength: 64, 'x-wp-ui': { custom: true } },
      address: { type: 'string', maxLength: 500, 'x-wp-ui': { custom: true } },
      coordinates: { type: 'object', 'x-wp-ui': { custom: true } },
      appearance: { type: 'object', 'x-wp-ui': { custom: true } },
    },
  },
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
      customFields: { type: 'object', 'x-wp-ui': { custom: true } },
      geometry: { type: 'object', 'x-wp-ui': { custom: true } },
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
      coordinates: { type: 'object', 'x-wp-ui': { custom: true } },
      customFields: { type: 'object', 'x-wp-ui': { custom: true } },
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
  customField: {
    type: 'object',
    required: ['key', 'name', 'target', 'valueType'],
    properties: {
      key: { type: 'string', pattern: '^[a-z][a-zA-Z0-9]*$', maxLength: 64, 'x-wp-ui': { custom: true } },
      name,
      target: { type: 'string', 'x-wp-ui': { custom: true } },
      valueType: { type: 'string', 'x-wp-ui': { custom: true } },
      options: { type: 'array', items: { type: 'string' }, 'x-wp-ui': { custom: true } },
      required: { type: 'boolean', default: false, 'x-wp-ui': { custom: true } },
    },
  },
};

/** The kinds of a custom field as the configuration documents spell them (CFG §4), in the order they are offered. */
export const valueTypes = ['string', 'integer', 'decimal', 'boolean', 'date', 'enum'] as const;
export type ValueType = (typeof valueTypes)[number];
const valueTypeOf: Record<CustomFieldKind, ValueType> = {
  string: 'string',
  int: 'integer',
  decimal: 'decimal',
  bool: 'boolean',
  date: 'date',
  enum: 'enum',
};
export const valueTypeOfKind = (kind: CustomFieldKind): ValueType => valueTypeOf[kind];

/** The members of a geometry that are set. */
export const geometryDocument = (geometry: DeviceGeometry | Coordinates | null | undefined): Record<string, number> =>
  Object.fromEntries(
    Object.entries(geometry ?? {}).filter((member): member is [string, number] => typeof member[1] === 'number'),
  );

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
      customFields: device.customFields,
      geometry: geometryDocument(device.geometry),
    },
    device.name,
  );
}

/** The `registry.site` document of the site. */
export function siteDocument(site: SiteRecord): Record<string, unknown> {
  return {
    name: site.name,
    timeZone: site.defaultTimezone,
    ...(site.address == null ? {} : { address: site.address }),
    coordinates: geometryDocument(site.coordinates),
    appearance:
      site.appearance == null
        ? {}
        : {
            skin: site.appearance.skin,
            colours: site.appearance.colours ?? {},
          },
  };
}

/** The `registry.location` document of a location. */
export function locationDocument(location: LocationRecord): Record<string, unknown> {
  return {
    name: location.name,
    kind: location.kind.charAt(0).toLowerCase() + location.kind.slice(1),
    ...(location.parentId === null ? {} : { parentId: location.parentId }),
    ...(location.tz === null ? {} : { timeZone: location.tz }),
    ...(location.address === null ? {} : { address: location.address }),
    coordinates: geometryDocument(location.coordinates),
    // A document without the member leaves the values as they are.
    ...(location.customFields === undefined ? {} : { customFields: location.customFields }),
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

/** The `registry.customField` document of a definition. */
export function customFieldDocument(field: CustomFieldRecord): Record<string, unknown> {
  return {
    key: field.key,
    name: field.label,
    target: field.target,
    valueType: valueTypeOfKind(field.kind),
    required: field.required,
    ...(field.kind === 'enum' ? { options: field.options } : {}),
  };
}

const merged = (edited: unknown, live: object): Record<string, unknown> => {
  const values = (edited ?? {}) as Record<string, unknown>;
  const removed = Object.keys(live).filter((key) => !(key in values));
  return { ...values, ...Object.fromEntries(removed.map((key) => [key, null])) };
};

/**
 * The JSON merge patch of a device quick edit (REG §11) from its edited document; attributes, custom fields and geometry
 * members of the `live` device the document no longer has are removed (`null`), a document without custom fields or
 * geometry leaves them alone.
 */
export function devicePatch(content: Record<string, unknown>, live?: DeviceRecord): Record<string, unknown> {
  return {
    name: content['name'] ?? null,
    locationId: content['locationId'],
    tags: content['tags'] ?? [],
    enabled: content['enabled'] ?? true,
    maintenance: content['maintenance'] ?? false,
    attributes: merged(content['attributes'], live?.attributes ?? {}),
    ...(content['customFields'] === undefined
      ? {}
      : { customFields: merged(content['customFields'], live?.customFields ?? {}) }),
    ...(content['geometry'] === undefined
      ? {}
      : { geometry: merged(content['geometry'], geometryDocument(live?.geometry ?? null)) }),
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
    return registry.patchDevice(id, devicePatch(content, live), version);
  },
  schema: registrySchemas.device,
  lockable: true,
  label: nameLabel,
};

export const siteObjectType: ConfigObjectType = {
  type: registryTypes.site,
  labelKey: 'config.registry.types.site',
  route: () => '/config/locations/site',
  read: async (api) => {
    const site = await registryApi(api).site();
    return { content: siteDocument(site), version: site.version };
  },
  schema: registrySchemas.site,
  permanent: true,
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
    const tag = (await registryApi(api).tags()).find((candidate) => candidate.id === id);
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

export const customFieldObjectType: ConfigObjectType = {
  type: registryTypes.customField,
  labelKey: 'config.registry.types.customField',
  route: (id) => `/config/custom-fields/${id}`,
  read: async (api, id) => {
    const field = (await registryApi(api).customFields()).find((candidate) => candidate.id === id);
    if (field === undefined) {
      throw new Error(`custom field ${id} not found`);
    }
    return { content: customFieldDocument(field), version: field.version };
  },
  schema: registrySchemas.customField,
  label: nameLabel,
};

/** The registry types the configuration extension handles (UIF §8). */
export const registryObjectTypes: readonly ConfigObjectType[] = [
  siteObjectType,
  deviceObjectType,
  locationObjectType,
  tagObjectType,
  linkObjectType,
  customFieldObjectType,
];
