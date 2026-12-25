import { useEffect, useState } from 'react';
import { accessEndedReason } from './client.ts';
import { useLiveSubscription } from './topics.ts';

/** Item of the `synoptics` topic (spec SYN §7.4). */
export interface SynopticItem {
  readonly id: string;
  readonly version: number;
  /** Stamp of what the caller would read; `null` in a list of all plans. */
  readonly view: string | null;
  /** The plan is deleted or may no longer be opened. */
  readonly removed: boolean;
}

export function decodeSynopticItem(raw: readonly unknown[]): SynopticItem {
  return {
    id: String(raw[0]),
    version: Number(raw[1]),
    view: typeof raw[2] === 'string' ? raw[2] : null,
    removed: raw[3] === true,
  };
}

/**
 * What the viewer does with its plan: `loading` shows nothing of it; `open` shows what was read for this `version`,
 * `view` and `snapshot`, and reads again when one of them changes; `closed` closes it.
 */
export type SynopticWatch =
  | { readonly status: 'loading' }
  | { readonly status: 'open'; readonly version: number; readonly view: string | null; readonly snapshot: number }
  | { readonly status: 'closed' };

const loading: SynopticWatch = { status: 'loading' };
const closed: SynopticWatch = { status: 'closed' };

/** The codes that say the plan is not to be had; anything else is a failure and is asked again. */
const refusals: ReadonlySet<string> = new Set([
  accessEndedReason,
  'synoptics.document.not_found',
  'api.live.filter_invalid',
]);
const retryMs = 5_000;

/** Watches one plan on the `synoptics` topic. */
export function useSynopticWatch(id: string): SynopticWatch {
  const [state, setState] = useState<{ id: string; watch: SynopticWatch; snapshots: number }>({
    id,
    watch: loading,
    snapshots: 0,
  });
  const set = (next: (snapshots: number) => SynopticWatch, counted = 0) => {
    setState((current) => {
      const snapshots = current.snapshots + counted;
      return { id, watch: next(snapshots), snapshots };
    });
  };
  const apply = (item: SynopticItem | undefined, snapshot: number): SynopticWatch =>
    item === undefined || item.removed ? closed : { status: 'open', version: item.version, view: item.view, snapshot };

  // After a failure the server holds no subscription: it is made again.
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    if (!failed) {
      return undefined;
    }
    const timer = setTimeout(() => {
      setFailed(false);
    }, retryMs);
    return () => {
      clearTimeout(timer);
    };
  }, [failed]);

  useLiveSubscription<SynopticItem, SynopticItem>('synoptics', failed ? undefined : { ids: [id] }, {
    decodeSnapshotItem: decodeSynopticItem,
    decodeDeltaItem: decodeSynopticItem,
    onSnapshot: (items, _sequence, complete) => {
      if (complete) {
        set((snapshots) => apply(items[0], snapshots), 1);
      }
    },
    onDelta: (item) => {
      set((snapshots) => apply(item, snapshots));
    },
    onResync: () => {
      set(() => loading);
    },
    onError: (error) => {
      const refused = refusals.has(error.code);
      set(() => (refused ? closed : loading));
      setFailed(!refused);
    },
  });

  // What is kept of another plan is not this one's.
  return state.id === id ? state.watch : loading;
}
