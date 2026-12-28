import { useQuery } from '@tanstack/react-query';
import type { ExpressionEnvironment, PropertyInfo } from '@watchpoint/expressions';
import { useDeviceStates } from '@watchpoint/live';
import { typeInfoOf, useOperation, type TypeDefinition } from '@watchpoint/operation';
import { createEvaluator, holds, knownOf, useLiveStale } from '@watchpoint/operation/synoptics';
import { useCallback, useMemo } from 'react';
import { useRegistryApi } from '../registry/queries.ts';

/** What a plan does not know of a device: the service refuses it (`ExpressionEnvironment.ForSynoptic`). */
const notInPlans = ['attributes', 'tags', 'location', 'maintenance', 'enabled', 'inSchedule', 'event'];
const noProperties: ReadonlyMap<string, PropertyInfo> = new Map();

const noCommands: NonNullable<TypeDefinition['commands']> = {};

/** Whether a condition holds now; `unknown` when that cannot be said, `wrong` when it cannot be worked out at all. */
export type Now = 'yes' | 'no' | 'unknown' | 'wrong';

/** The device an element shows, as its rules see it: what its type has, and what is known of it now. */
export function useBoundDevice(device: string | undefined) {
  const { api } = useOperation();
  const registry = useRegistryApi();
  const type = useQuery({
    queryKey: ['config', 'synoptics', 'boundType', device],
    enabled: device !== undefined,
    queryFn: async () => {
      const { id, version } = (await registry.device(device ?? '')).type;
      const path = `/api/v1/types/${encodeURIComponent(id)}/versions/${encodeURIComponent(String(version))}`;
      return (await api.send<TypeDefinition>('GET', path)).body;
    },
  });
  const site = useQuery({
    queryKey: ['config', 'synoptics', 'siteZone'],
    enabled: device !== undefined,
    queryFn: () => registry.site(),
  });
  const ids = useMemo(() => (device === undefined ? [] : [device]), [device]);
  const states = useDeviceStates(ids);
  const stale = useLiveStale();
  const own = stale || device === undefined ? undefined : states.get(device);
  const evaluate = useMemo(() => createEvaluator(), []);
  const definition = type.data;
  const siteTimeZone = site.data?.defaultTimezone ?? 'UTC';
  const env = useMemo<ExpressionEnvironment>(
    () => ({ deviceTypes: definition === undefined ? [] : [typeInfoOf(definition)], unavailable: notInPlans }),
    [definition],
  );
  const properties = useMemo(
    () => (definition === undefined ? noProperties : new Map(Object.entries(typeInfoOf(definition).properties))),
    [definition],
  );
  /** Those of which nothing is kept, so that they have no trend. */
  const unrecorded = useMemo(
    () =>
      new Set(
        Object.entries(definition?.properties ?? {}).flatMap(([path, p]) => (p.history?.mode === 'none' ? [path] : [])),
      ),
    [definition],
  );
  const commands = definition?.commands ?? noCommands;
  /** The answer the viewer would give (spec SYN §4.2). */
  const judge = useCallback(
    (when: unknown): Now => {
      try {
        const answer = holds(
          when,
          knownOf(own),
          evaluate({ device: own, type: definition, now: Date.now(), siteTimeZone }),
        );
        return answer === undefined || own === undefined ? 'unknown' : answer ? 'yes' : 'no';
      } catch {
        return 'wrong';
      }
    },
    [own, definition, evaluate, siteTimeZone],
  );
  return {
    /** The type is read, or there is none to read. */
    ready: device === undefined || definition !== undefined,
    error: type.error ?? undefined,
    env,
    properties,
    unrecorded,
    commands,
    judge,
  };
}
/** A device as the registry has it. */
export function useDevice(device: string | undefined) {
  const registry = useRegistryApi();
  return useQuery({
    queryKey: ['config', 'synoptics', 'device', device],
    enabled: device !== undefined,
    queryFn: () => registry.device(device ?? ''),
  });
}
export type BoundDevice = ReturnType<typeof useBoundDevice>;
