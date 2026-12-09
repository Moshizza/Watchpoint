import { createContext, createElement, useContext, useEffect, useMemo, type ReactNode } from 'react';
import { useStore } from 'zustand';
import type { AggregateCounts } from './decode.ts';
import { aggregateKey, type AggregateScope, type DeviceStateManager, type DeviceStateView } from './devices.ts';

const ManagerContext = createContext<DeviceStateManager | undefined>(undefined);

export function DeviceStateProvider(props: { manager: DeviceStateManager; children: ReactNode }) {
  return createElement(ManagerContext.Provider, { value: props.manager }, props.children);
}

function useManager(): DeviceStateManager {
  const manager = useContext(ManagerContext);
  if (manager === undefined) {
    throw new Error('DeviceStateProvider is missing');
  }
  return manager;
}

/** States of the given devices (absent while unknown); subscribes while the component is mounted. */
export function useDeviceStates(ids: readonly string[]): ReadonlyMap<string, DeviceStateView> {
  const manager = useManager();
  const key = ids.join(',');
  useEffect(() => manager.acquireDevices(key === '' ? [] : key.split(',')), [manager, key]);
  const devices = useStore(manager.store, (state) => state.devices);
  return useMemo(() => {
    const result = new Map<string, DeviceStateView>();
    for (const id of key === '' ? [] : key.split(',')) {
      const view = devices.get(id);
      if (view !== undefined) {
        result.set(id, view);
      }
    }
    return result;
  }, [devices, key]);
}

export function useDeviceState(id: string | undefined): DeviceStateView | undefined {
  const states = useDeviceStates(id === undefined ? [] : [id]);
  return id === undefined ? undefined : states.get(id);
}

/** Counts by overall state for the given scopes, keyed by `kind:id` (see {@link aggregateKey}). */
export function useAggregates(scopes: readonly AggregateScope[]): ReadonlyMap<string, AggregateCounts> {
  const manager = useManager();
  const key = scopes.map(aggregateKey).join(',');
  useEffect(() => manager.acquireAggregates(scopes), [manager, key]); // eslint-disable-line react-hooks/exhaustive-deps
  const aggregates = useStore(manager.store, (state) => state.aggregates);
  return useMemo(() => {
    const result = new Map<string, AggregateCounts>();
    for (const scope of scopes) {
      const counts = aggregates.get(aggregateKey(scope));
      if (counts !== undefined) {
        result.set(aggregateKey(scope), counts);
      }
    }
    return result;
  }, [aggregates, key]); // eslint-disable-line react-hooks/exhaustive-deps
}
