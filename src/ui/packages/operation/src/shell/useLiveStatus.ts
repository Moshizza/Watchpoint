import { useSyncExternalStore } from 'react';
import { useOperation } from '../app/context.tsx';
import type { LiveStatusSnapshot } from '../shared/liveStatus.ts';

/** Current live connection status and the time of the last update. */
export function useLiveStatus(): LiveStatusSnapshot {
  const { liveStatus } = useOperation();
  return useSyncExternalStore(liveStatus.subscribe, liveStatus.get);
}

/** True while live values cannot be trusted (not connected): values show a stale marker. */
export function useLiveStale(): boolean {
  return useLiveStatus().status !== 'connected';
}
