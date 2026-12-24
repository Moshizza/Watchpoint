import { createContext, createElement, useContext, useEffect, useRef, useState, type ReactNode } from 'react';
import { accessEndedReason, type LiveClient, type SubscriptionHandlers } from './client.ts';

/** The part of {@link LiveClient} the topic hooks use (`FakeLiveHub` of `@watchpoint/testing` satisfies it). */
export type LiveSubscriber = Pick<LiveClient, 'subscribe'>;

const LiveClientContext = createContext<LiveSubscriber | undefined>(undefined);

/** Makes the live client available to the topic hooks (spec UIC §5). */
export function LiveClientProvider(props: { client: LiveSubscriber; children: ReactNode }) {
  return createElement(LiveClientContext.Provider, { value: props.client }, props.children);
}

export function useLiveClient(): LiveSubscriber {
  const client = useContext(LiveClientContext);
  if (client === undefined) {
    throw new Error('LiveClientProvider is missing');
  }
  return client;
}

/**
 * Subscribes to a topic while mounted and `filter` is not `undefined`; re-subscribes when the filter's JSON changes.
 * The handlers may change between renders without re-subscribing.
 */
export function useLiveSubscription<TItem, TDelta>(
  topic: string,
  filter: unknown,
  handlers: SubscriptionHandlers<TItem, TDelta>,
): void {
  const client = useLiveClient();
  const latest = useRef(handlers);
  useEffect(() => {
    latest.current = handlers;
  });
  const key = filter === undefined ? undefined : JSON.stringify(filter);
  useEffect(() => {
    if (key === undefined) {
      return undefined;
    }
    const current = latest.current;
    const subscription = client.subscribe<TItem, TDelta>(topic, JSON.parse(key) as unknown, {
      onSnapshot: (items, sequence, complete) => latest.current.onSnapshot(items, sequence, complete),
      onDelta: (delta, sequence) => latest.current.onDelta(delta, sequence),
      onResync: (reason) => latest.current.onResync(reason),
      onError: (error) => latest.current.onError?.(error),
      ...(current.decodeSnapshotItem === undefined ? {} : { decodeSnapshotItem: current.decodeSnapshotItem }),
      ...(current.decodeDeltaItem === undefined ? {} : { decodeDeltaItem: current.decodeDeltaItem }),
    });
    return () => {
      void subscription.close();
    };
  }, [client, topic, key]);
}

export interface LiveCollection<T> {
  /** Items by key, in snapshot order then arrival order of new keys. */
  readonly items: ReadonlyMap<string, T>;
  /** False until the first complete snapshot (and again after a resync). */
  readonly ready: boolean;
  /** The right to view the topic was lost: the server ended the subscription, or refused it (API §8.6). */
  readonly accessEnded?: boolean;
}

export interface LiveCollectionOptions<T> {
  key: (item: T) => string;
  decode?: (raw: readonly unknown[]) => T;
  /** Drop the item instead of upserting it (e.g. an approval that is no longer waiting). */
  removes?: (item: T) => boolean;
}

/** A keyed collection kept from a topic's snapshot and upsert deltas (`commands`, `approvals`, `commandGroups`…). */
export function useLiveCollection<T>(
  topic: string,
  filter: unknown,
  options: LiveCollectionOptions<T>,
): LiveCollection<T> {
  const [state, setState] = useState<LiveCollection<T>>({ items: new Map(), ready: false });
  const pending = useRef(new Map<string, T>());
  const keep = (item: T) => !(options.removes?.(item) ?? false);
  useLiveSubscription<T, T>(topic, filter, {
    onSnapshot: (items, _sequence, complete) => {
      for (const item of items) {
        if (keep(item)) {
          pending.current.set(options.key(item), item);
        }
      }
      if (complete) {
        const next = pending.current;
        pending.current = new Map();
        setState({ items: next, ready: true });
      }
    },
    onDelta: (item) => {
      setState((previous) => {
        const next = new Map(previous.items);
        if (keep(item)) {
          next.set(options.key(item), item);
        } else {
          next.delete(options.key(item));
        }
        return { items: next, ready: previous.ready };
      });
    },
    onResync: () => {
      pending.current = new Map();
      setState({ items: new Map(), ready: false });
    },
    onError: (error) => {
      if (error.code === accessEndedReason) {
        setState({ items: new Map(), ready: false, accessEnded: true });
      }
    },
    ...(options.decode === undefined ? {} : { decodeSnapshotItem: options.decode, decodeDeltaItem: options.decode }),
  });
  return state;
}
