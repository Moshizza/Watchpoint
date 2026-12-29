import { useQueries, useQuery } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { useDeviceStates } from '@watchpoint/live';
import { useOperation, type TypeDefinition } from '@watchpoint/operation';
import {
  createEvaluator,
  drawList,
  looksOf,
  maxDevices,
  readPlan,
  type DrawItem,
} from '@watchpoint/operation/synoptics';
import { useMemo, useState } from 'react';
import { useRegistryApi } from '../registry/queries.ts';
import type { PlanDocument } from './document.ts';
import { atFirst, simulated, typeKey, type Invented, type Known } from './simulation.ts';

const nobody: readonly string[] = [];
const nothing: readonly DrawItem[] = [];

/**
 * The simulation of the editor (spec SYN §11). It lives as long as the page of the plan: nothing of it is written anywhere.
 * Of what is live it takes which devices the person sees and their types, never a state.
 */
export function useSimulation(document: PlanDocument) {
  const t = useT('app');
  const { culture } = useCulture();
  const { api } = useOperation();
  const registry = useRegistryApi();
  const [invented, setInvented] = useState<Invented>();
  /** For rules that ask for the time: that at which it was switched on. */
  const [since, setSince] = useState(0);
  const on = invented !== undefined;
  const items = useMemo(() => {
    const plan = on ? readPlan(document) : undefined;
    return plan === undefined
      ? nothing
      : drawList(plan, { culture, words: { deleted: '', unavailable: '', broken: '' } });
  }, [on, document, culture]);
  const all = useMemo(
    () => [...new Set(items.flatMap((i) => [...(i.device === undefined ? [] : [i.device]), ...i.members]))],
    [items],
  );
  const states = useDeviceStates(all.length > maxDevices ? nobody : all);
  // The same text while only states change.
  const seen = JSON.stringify(
    all.flatMap((id): Known[] => {
      const state = states.get(id);
      return state === undefined
        ? []
        : [{ id, name: state.displayName ?? id, typeId: state.typeId, typeVersion: state.typeVersion }];
    }),
  );
  const known = useMemo(() => JSON.parse(seen) as Known[], [seen]);
  const read = useQueries({
    queries: [...new Set(known.map(typeKey))].map((path) => ({
      queryKey: ['type', path],
      queryFn: async () => (await api.send<TypeDefinition>('GET', `/api/v1/types/${path}`)).body,
      staleTime: Infinity,
    })),
    combine: (results) => ({
      types: new Map(results.flatMap(({ data }) => (data === undefined ? [] : [[keyOf(data), data] as const]))),
      reading: results.some((one) => one.isPending),
    }),
  });
  const zone = useQuery({
    queryKey: ['config', 'synoptics', 'siteZone'],
    enabled: on,
    queryFn: () => registry.site(),
  }).data?.defaultTimezone;
  const evaluate = useMemo(() => createEvaluator(), []);
  const { types, reading } = read;
  const looks = useMemo(() => {
    if (invented === undefined) {
      return undefined;
    }
    const data = simulated(items, known, types, invented, {
      culture,
      counted: (state, count) => t(state === 'alarm' ? 'synoptics.alarms' : 'synoptics.faults', { count }),
    });
    const typeOf = new Map(known.map((device) => [device.id, types.get(typeKey(device))]));
    return looksOf(items, data, ({ device = '' }) =>
      evaluate({
        device: data.devices.get(device),
        type: typeOf.get(device),
        now: since,
        siteTimeZone: zone ?? 'UTC',
      }),
    );
  }, [invented, items, known, types, culture, evaluate, since, zone, t]);
  return {
    invented,
    items,
    known,
    types,
    reading,
    /** Devices of the plan that the person does not see, or that are not known yet. */
    unknown: all.length - known.length,
    /** How each element looks in it; nothing while it is off. */
    looks,
    change: setInvented,
    toggle: () => {
      setSince(Date.now());
      setInvented(on ? undefined : atFirst);
    },
  };
}
export type Simulation = ReturnType<typeof useSimulation>;

const keyOf = ({ ref }: TypeDefinition) => typeKey({ typeId: ref.id, typeVersion: ref.version });
