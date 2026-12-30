import { useQuery } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useOperation } from '@watchpoint/operation';
import { useMemo } from 'react';
import { integrationsApi, type ConnectionRecord } from './integrationsApi.ts';

/** The integrations API over the shell's client. */
export function useIntegrationsApi() {
  const { api } = useOperation();
  return useMemo(() => integrationsApi(api), [api]);
}

export const integrationKeys = {
  packages: ['integrations', 'packages'] as const,
  package: (id: string, version: string) => ['integrations', 'packages', id, version] as const,
  doc: (id: string, version: string, path: string) => ['integrations', 'packages', id, version, 'doc', path] as const,
  schema: (id: string, version: string, serverType: string) =>
    ['integrations', 'schema', id, version, serverType] as const,
  connections: ['integrations', 'connections'] as const,
  connection: (id: string) => ['integrations', 'connections', id] as const,
  deletion: (id: string) => ['integrations', 'deletion', id] as const,
  events: (id: string, hours: number) => ['integrations', 'connections', id, 'events', hours] as const,
  diagnostics: (id: string) => ['integrations', 'diagnostics', id] as const,
  discovered: (id: string) => ['integrations', 'discovered', id] as const,
  discoveredCounts: (id: string) => ['integrations', 'discoveredCounts', id] as const,
  servers: (id: string) => ['integrations', 'servers', id] as const,
  job: (id: string) => ['integrations', 'job', id] as const,
  hosts: ['integrations', 'hosts'] as const,
  upgrade: (id: string) => ['integrations', 'upgrade', id] as const,
  batches: ['integrations', 'batches'] as const,
  batch: (id: string) => ['integrations', 'batches', id] as const,
};

export function usePackages() {
  const integrations = useIntegrationsApi();
  return useQuery({ queryKey: integrationKeys.packages, queryFn: integrations.packages });
}

export function usePackage(id: string, version: string) {
  const integrations = useIntegrationsApi();
  return useQuery({ queryKey: integrationKeys.package(id, version), queryFn: () => integrations.package(id, version) });
}

export function useConnections(options: { enabled?: boolean } = {}) {
  const integrations = useIntegrationsApi();
  return useQuery({
    queryKey: integrationKeys.connections,
    queryFn: integrations.connections,
    enabled: options.enabled ?? true,
  });
}

export function useConnection(
  id: string,
  options: { pollMs?: number | ((connection: ConnectionRecord | undefined) => number) } = {},
) {
  const { pollMs = false } = options;
  const integrations = useIntegrationsApi();
  return useQuery({
    queryKey: integrationKeys.connection(id),
    queryFn: () => integrations.connection(id),
    refetchInterval: typeof pollMs === 'function' ? ({ state }) => pollMs(state.data) : pollMs,
  });
}

/** The settings schema of a connector (never changes for a version). */
export function useSettingsSchema(connector: { packageId: string; version: string; serverType: string } | undefined) {
  const integrations = useIntegrationsApi();
  const { packageId = '', version = '', serverType = '' } = connector ?? {};
  return useQuery({
    queryKey: integrationKeys.schema(packageId, version, serverType),
    queryFn: () => integrations.settingsSchema(packageId, version, serverType),
    enabled: connector !== undefined,
    staleTime: Infinity,
  });
}

/** True for the answers of a server that does not offer something: an unmapped route, or an unsupported feature. */
export const isNotOffered = (error: unknown) =>
  error instanceof ApiError && (error.status === 404 || error.status === 405 || error.code.endsWith('.not_supported'));
