import type { DeviceState, PropertyState, Quality } from '@watchpoint/model';
import { createStore, type StoreApi } from 'zustand/vanilla';
import type { LiveClient, LiveSubscription } from './client.ts';
import {
  decodeAggregate,
  decodeDeviceDelta,
  decodeDeviceState,
  type AggregateCounts,
  type DeviceDelta,
} from './decode.ts';

/** A device state with client-side helpers (spec UIC §5.1). */
export interface DeviceStateView extends DeviceState {
  /** Quality of a property as the user should read it: `stale` when the device or its server cannot be reached. */
  effectiveQuality(path: string): Quality;
  /** The device's data is not current: its server is unavailable or the device is offline. */
  readonly isStale: boolean;
}

export function toView(state: DeviceState): DeviceStateView {
  const isStale = state.serverUnavailable || state.health.connectivity === 'offline';
  return {
    ...state,
    isStale,
    effectiveQuality(path) {
      if (isStale) {
        return 'stale';
      }
      return state.properties[path]?.quality ?? 'bad';
    },
  };
}

function applyDelta(view: DeviceStateView, delta: DeviceDelta): DeviceStateView {
  const properties: Record<string, PropertyState> = { ...view.properties, ...delta.changed };
  return toView({
    id: view.id,
    displayName: view.displayName,
    kind: view.kind,
    typeId: view.typeId,
    typeVersion: view.typeVersion,
    overall: delta.overall ?? view.overall,
    underlying: view.underlying,
    cause: view.cause,
    serverUnavailable: delta.serverUnavailable ?? view.serverUnavailable,
    health: delta.health ?? view.health,
    properties,
    sequence: delta.seq,
    updatedAt: delta.updatedAt ?? view.updatedAt,
  });
}

export interface AggregateScope {
  readonly kind: string;
  readonly id: string;
}

export const aggregateKey = (scope: AggregateScope): string => `${scope.kind}:${scope.id.toLowerCase()}`;

export interface LiveStoreState {
  readonly devices: ReadonlyMap<string, DeviceStateView>;
  readonly aggregates: ReadonlyMap<string, AggregateCounts>;
}

export interface DeviceStateManagerOptions {
  client: Pick<LiveClient, 'subscribe'>;
  /** Interest changes are collected for this long before the subscriptions are updated (default 100 ms). */
  debounceMs?: number;
  /** An id nobody needs any more stays subscribed this long (default 5 s). */
  graceMs?: number;
  /** Ids per `devices` subscription (default 2,000, the server limit). */
  chunkSize?: number;
  /** Schedules the frame in which pending updates are applied (default `requestAnimationFrame`). */
  requestFrame?: (callback: () => void) => void;
}

export interface DeviceStateManager {
  readonly store: StoreApi<LiveStoreState>;
  /** Registers interest in devices; call the returned function when the component no longer needs them. */
  acquireDevices(ids: readonly string[]): () => void;
  acquireAggregates(scopes: readonly AggregateScope[]): () => void;
}

interface Chunk {
  ids: Set<string>;
  subscription: LiveSubscription | undefined;
  closing: boolean;
}

type Update =
  | { kind: 'devices'; states: DeviceState[] }
  | { kind: 'delta'; delta: DeviceDelta }
  | { kind: 'clear'; ids: ReadonlySet<string> }
  | { kind: 'aggregates'; items: AggregateCounts[] }
  | { kind: 'remove'; ids: readonly string[] };

const defaultFrame = (callback: () => void) => {
  if (typeof requestAnimationFrame === 'function') {
    requestAnimationFrame(() => {
      callback();
    });
  } else {
    setTimeout(callback, 16);
  }
};

/** Ref-counted, viewport-friendly subscription manager on top of the live client (spec UIC §5.1). */
export function createDeviceStateManager(options: DeviceStateManagerOptions): DeviceStateManager {
  const debounceMs = options.debounceMs ?? 100;
  const graceMs = options.graceMs ?? 5_000;
  const chunkSize = options.chunkSize ?? 2_000;
  const requestFrame = options.requestFrame ?? defaultFrame;
  const store = createStore<LiveStoreState>(() => ({ devices: new Map(), aggregates: new Map() }));

  // --- batching: everything the live client delivers is applied in one store update per frame ---
  let pending: Update[] = [];
  let framePlanned = false;
  const enqueue = (update: Update) => {
    pending.push(update);
    if (!framePlanned) {
      framePlanned = true;
      requestFrame(flush);
    }
  };
  const flush = () => {
    framePlanned = false;
    const updates = pending;
    pending = [];
    if (updates.length === 0) {
      return;
    }
    const current = store.getState();
    const devices = new Map(current.devices);
    const aggregates = new Map(current.aggregates);
    for (const update of updates) {
      switch (update.kind) {
        case 'devices':
          for (const state of update.states) {
            devices.set(state.id, toView(state));
          }
          break;
        case 'delta': {
          const view = devices.get(update.delta.id);
          if (view !== undefined) {
            devices.set(view.id, applyDelta(view, update.delta));
          }
          break;
        }
        case 'clear':
        case 'remove':
          for (const id of update.ids) {
            devices.delete(id);
          }
          break;
        case 'aggregates':
          for (const item of update.items) {
            aggregates.set(aggregateKey({ kind: item.kind, id: item.scopeId }), item);
          }
          break;
      }
    }
    store.setState({ devices, aggregates });
  };

  // --- devices: interest by id, subscriptions in chunks ---
  const interest = new Map<string, number>();
  const graceTimers = new Map<string, ReturnType<typeof setTimeout>>();
  const chunks: Chunk[] = [];
  let syncTimer: ReturnType<typeof setTimeout> | undefined;

  const planSync = () => {
    clearTimeout(syncTimer);
    syncTimer = setTimeout(syncDevices, debounceMs);
  };

  const wanted = (id: string) => (interest.get(id) ?? 0) > 0 || graceTimers.has(id);

  const openChunk = (chunk: Chunk) => {
    const subscription = options.client.subscribe<DeviceState, DeviceDelta>(
      'devices',
      { ids: [...chunk.ids] },
      {
        decodeSnapshotItem: decodeDeviceState,
        decodeDeltaItem: decodeDeviceDelta,
        onSnapshot: (items) => {
          enqueue({ kind: 'devices', states: items });
        },
        onDelta: (delta) => {
          enqueue({ kind: 'delta', delta });
        },
        onResync: () => {
          enqueue({ kind: 'clear', ids: new Set(chunk.ids) });
        },
      },
    );
    chunk.subscription = subscription;
  };

  const syncDevices = () => {
    const removed: string[] = [];
    const touched = new Set<Chunk>();
    for (const chunk of chunks) {
      for (const id of [...chunk.ids]) {
        if (!wanted(id)) {
          chunk.ids.delete(id);
          removed.push(id);
          touched.add(chunk);
        }
      }
    }
    const known = new Set(chunks.flatMap((c) => [...c.ids]));
    for (const id of interest.keys()) {
      if (!wanted(id) || known.has(id)) {
        continue;
      }
      let target = chunks.find((c) => !c.closing && c.ids.size < chunkSize);
      if (target === undefined) {
        target = { ids: new Set(), subscription: undefined, closing: false };
        chunks.push(target);
      }
      target.ids.add(id);
      touched.add(target);
      known.add(id);
    }
    for (const chunk of touched) {
      if (chunk.ids.size === 0) {
        chunk.closing = true;
        void chunk.subscription?.close();
        chunks.splice(chunks.indexOf(chunk), 1);
      } else if (chunk.subscription === undefined) {
        openChunk(chunk);
      } else {
        void chunk.subscription.update({ ids: [...chunk.ids] });
      }
    }
    if (removed.length > 0) {
      enqueue({ kind: 'remove', ids: removed });
    }
  };

  const release = (id: string) => {
    const count = (interest.get(id) ?? 0) - 1;
    if (count > 0) {
      interest.set(id, count);
      return;
    }
    interest.delete(id);
    // Keep the subscription for a while: navigating back and forth must not resubscribe.
    graceTimers.set(
      id,
      setTimeout(() => {
        graceTimers.delete(id);
        planSync();
      }, graceMs),
    );
  };

  // --- aggregates: one subscription for all interesting scopes ---
  const scopeInterest = new Map<string, { scope: AggregateScope; count: number }>();
  let aggregateSub: LiveSubscription | undefined;
  let aggregateTimer: ReturnType<typeof setTimeout> | undefined;

  const syncAggregates = () => {
    const scopes = [...scopeInterest.values()].map((s) => ({ kind: s.scope.kind, id: s.scope.id }));
    if (scopes.length === 0) {
      void aggregateSub?.close();
      aggregateSub = undefined;
      return;
    }
    if (aggregateSub === undefined) {
      aggregateSub = options.client.subscribe<AggregateCounts, AggregateCounts>(
        'aggregates',
        { scopes },
        {
          decodeSnapshotItem: decodeAggregate,
          decodeDeltaItem: decodeAggregate,
          onSnapshot: (items) => {
            enqueue({ kind: 'aggregates', items });
          },
          onDelta: (item) => {
            enqueue({ kind: 'aggregates', items: [item] });
          },
          onResync: () => undefined,
        },
      );
    } else {
      void aggregateSub.update({ scopes });
    }
  };

  return {
    store,
    acquireDevices(ids) {
      const unique = [...new Set(ids)];
      for (const id of unique) {
        interest.set(id, (interest.get(id) ?? 0) + 1);
        const timer = graceTimers.get(id);
        if (timer !== undefined) {
          clearTimeout(timer);
          graceTimers.delete(id);
        }
      }
      planSync();
      let released = false;
      return () => {
        if (!released) {
          released = true;
          unique.forEach(release);
        }
      };
    },
    acquireAggregates(scopes) {
      for (const scope of scopes) {
        const key = aggregateKey(scope);
        const entry = scopeInterest.get(key);
        scopeInterest.set(key, { scope, count: (entry?.count ?? 0) + 1 });
      }
      clearTimeout(aggregateTimer);
      aggregateTimer = setTimeout(syncAggregates, debounceMs);
      let released = false;
      return () => {
        if (released) {
          return;
        }
        released = true;
        for (const scope of scopes) {
          const key = aggregateKey(scope);
          const entry = scopeInterest.get(key);
          if (entry !== undefined && entry.count > 1) {
            scopeInterest.set(key, { scope: entry.scope, count: entry.count - 1 });
          } else {
            scopeInterest.delete(key);
          }
        }
        clearTimeout(aggregateTimer);
        aggregateTimer = setTimeout(syncAggregates, graceMs);
      };
    },
  };
}
