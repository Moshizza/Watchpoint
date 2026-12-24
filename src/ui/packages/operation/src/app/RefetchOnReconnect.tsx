import { useQueryClient, type Query } from '@tanstack/react-query';
import { useEffect } from 'react';
import { useOperation } from './context.tsx';

/**
 * Repeats the failed queries that are on screen, once each, when the live connection returns (spec UIO §6.1): a node
 * that restarts refuses requests until it is ready. Only those: every client reconnects at the same moment.
 */
export function RefetchOnReconnect() {
  const client = useQueryClient();
  const { liveStatus } = useOperation();
  useEffect(() => {
    let previous = liveStatus.get().status;
    return liveStatus.subscribe(() => {
      const { status } = liveStatus.get();
      const returned = status === 'connected' && previous !== 'connected';
      previous = status;
      if (!returned) {
        return;
      }
      // Which queries to repeat, not what a page shows.
      // eslint-disable-next-line no-restricted-syntax
      const failed = (query: Query) => query.state.status === 'error' && query.state.fetchStatus === 'idle';
      // A request sent before the connection returned may still be refused: it is looked at when it ends.
      const running = new Set(client.getQueryCache().findAll({ type: 'active', fetchStatus: 'fetching' }));
      void client.refetchQueries({ type: 'active', predicate: failed });
      if (running.size > 0) {
        void client
          .refetchQueries({ type: 'active', predicate: (query) => running.has(query) }, { cancelRefetch: false })
          .then(() =>
            client.refetchQueries({ type: 'active', predicate: (query) => running.has(query) && failed(query) }),
          );
      }
    });
  }, [client, liveStatus]);
  return null;
}

/**
 * Reads everything again after a change of the user's rights (API §8.6): what may be seen over REST changed with it,
 * and only the live connection is told. Once per change, not per open list.
 */
export function RefetchOnRightsChange() {
  const client = useQueryClient();
  const { live } = useOperation();
  useEffect(() => live.onRightsChanged?.(() => void client.invalidateQueries()), [client, live]);
  return null;
}
