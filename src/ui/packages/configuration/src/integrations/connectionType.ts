import type { ConfigObjectType, ObjectSchema } from '../shared/objectTypes.ts';
import type { LocalizedName } from '../shared/configApi.ts';
import { integrationsApi, type ConnectionPatch, type ConnectionRecord, type HostModeName } from './integrationsApi.ts';

/** CFG type of a connection (CFG §5). */
export const connectionType = 'integrations.connection';

const custom = { 'x-wp-ui': { custom: true } } as const;

/** The connection document (CFG §5); every field has a part of its own in the editor. */
export const connectionSchema: ObjectSchema = {
  type: 'object',
  required: ['name', 'package', 'serverType', 'locationId'],
  properties: {
    name: {
      type: 'object',
      required: ['default'],
      properties: { default: { type: 'string', minLength: 1, maxLength: 128 } },
      ...custom,
    },
    package: { type: 'string', ...custom },
    serverType: { type: 'string', ...custom },
    locationId: { type: 'string', ...custom },
    settings: { type: 'object', ...custom },
    hostMode: { type: 'string', enum: ['inProcess', 'isolated', 'remote'], ...custom },
    enabled: { type: 'boolean', ...custom },
    autoImport: { type: 'boolean', ...custom },
    describeInterval: { type: 'string', ...custom },
  },
};

/** The `integrations.connection` document of a connection (what CFG's `IntegrationsConfig` gives). */
export function connectionDocument(connection: ConnectionRecord): Record<string, unknown> {
  return {
    name: connection.name,
    package: `${connection.packageId}@${connection.packageVersion}`,
    serverType: connection.serverType,
    locationId: connection.locationId,
    settings: connection.settings,
    hostMode: connection.hostMode,
    enabled: connection.enabled,
    autoImport: connection.autoImport,
    describeInterval: connection.describeInterval,
  };
}

/**
 * The quick edit of a connection document (`PATCH /connections/{id}`). `enabled` is left out (start and stop change
 * it), and so is the host mode of a connection on a remote host: the document does not say which host.
 */
export function connectionPatch(content: Record<string, unknown>): ConnectionPatch {
  const hostMode = content['hostMode'] as HostModeName | undefined;
  return {
    name: content['name'] as LocalizedName,
    settings: (content['settings'] ?? {}) as Record<string, unknown>,
    locationId: content['locationId'] as string,
    autoImport: content['autoImport'] === true,
    ...(typeof content['describeInterval'] === 'string' ? { describeInterval: content['describeInterval'] } : {}),
    ...(hostMode === undefined || hostMode === 'remote' ? {} : { hostMode }),
  };
}

export const connectionObjectType: ConfigObjectType = {
  type: connectionType,
  labelKey: 'config.integrations.connection',
  route: (id) => `/config/integrations/connections/${id}`,
  read: async (api, id) => {
    const connection = await integrationsApi(api).connection(id);
    return { content: connectionDocument(connection), version: connection.version };
  },
  quickEdit: (api, id, content, version) => integrationsApi(api).patchConnection(id, connectionPatch(content), version),
  schema: connectionSchema,
  lockable: true,
  label: (content) => (content?.['name'] as LocalizedName | undefined)?.default,
};
