import { act, renderHook } from '@testing-library/react';
import type { ReactNode } from 'react';
import { describe, expect, it, vi } from 'vitest';
import type { LiveClient, SubscriptionHandlers } from './client.ts';
import { LiveClientProvider } from './topics.ts';
import { decodeSynopticItem, useSynopticWatch, type SynopticItem } from './synoptics.ts';

function setup() {
  const filters: unknown[] = [];
  let handlers: SubscriptionHandlers<SynopticItem, SynopticItem> | undefined;
  const close = vi.fn(() => Promise.resolve());
  const client: Pick<LiveClient, 'subscribe'> = {
    subscribe: <TItem, TDelta>(_topic: string, filter: unknown, next: SubscriptionHandlers<TItem, TDelta>) => {
      filters.push(filter);
      handlers = next as unknown as SubscriptionHandlers<SynopticItem, SynopticItem>;
      return { lastSequence: 0, update: () => Promise.resolve(), close };
    },
  };
  const wrapper = ({ children }: { children: ReactNode }) => (
    <LiveClientProvider client={client}>{children}</LiveClientProvider>
  );
  const view = renderHook(({ id }) => useSynopticWatch(id), { wrapper, initialProps: { id: 'p1' } });
  const server = () => {
    if (handlers === undefined) {
      throw new Error('not subscribed');
    }
    return handlers;
  };
  return { view, filters, server, close };
}

const item = (over: Partial<SynopticItem> = {}): SynopticItem => ({
  id: 'p1',
  version: 1,
  view: 'a',
  removed: false,
  ...over,
});

describe('synoptics topic', () => {
  it('SYN-U-138 decodes the positional item', () => {
    expect(decodeSynopticItem(['p1', 3, null, false])).toEqual({ id: 'p1', version: 3, view: null, removed: false });
  });

  it('SYN-U-139 follows one plan through snapshot, publish and removal', () => {
    const { view, filters, server } = setup();
    expect(filters).toEqual([{ ids: ['p1'] }]);
    expect(view.result.current).toEqual({ status: 'loading' });

    act(() => server().onSnapshot([item()], 1, true));
    expect(view.result.current).toEqual({ status: 'open', version: 1, view: 'a', snapshot: 1 });

    act(() => server().onDelta(item({ version: 2, view: 'b' }), 2));
    expect(view.result.current).toEqual({ status: 'open', version: 2, view: 'b', snapshot: 1 });

    act(() => server().onDelta(item({ removed: true }), 3));
    expect(view.result.current).toEqual({ status: 'closed' });
  });

  it('SYN-U-140 keeps nothing on a resync, and every new snapshot is read again', () => {
    const { view, server } = setup();
    act(() => server().onSnapshot([item()], 1, true));
    act(() => server().onResync('rightsChanged'));
    expect(view.result.current).toEqual({ status: 'loading' });
    act(() => server().onSnapshot([item()], 2, true));
    expect(view.result.current).toMatchObject({ status: 'open', snapshot: 2 });

    // A snapshot that replaces without a resync (a reconnect before any change) is a new reading too.
    act(() => server().onSnapshot([item()], 3, true));
    expect(view.result.current).toMatchObject({ snapshot: 3 });

    act(() => server().onSnapshot([], 4, true));
    expect(view.result.current).toEqual({ status: 'closed' });
  });

  it('SYN-U-146 closes on a refusal only; another failure shows nothing and is asked again', () => {
    vi.useFakeTimers();
    try {
      const { view, server, filters, close } = setup();
      act(() => server().onSnapshot([item()], 1, true));

      act(() => server().onError?.({ code: 'api.live.subscribe_failed' } as never));
      expect(view.result.current).toEqual({ status: 'loading' });
      expect(close).toHaveBeenCalled();

      act(() => void vi.advanceTimersByTime(5_000));
      expect(filters).toEqual([{ ids: ['p1'] }, { ids: ['p1'] }]);
      act(() => server().onSnapshot([item()], 2, true));
      expect(view.result.current).toMatchObject({ status: 'open' });
    } finally {
      vi.useRealTimers();
    }
  });

  it('SYN-U-141 is closed when the subscription is refused, and starts over for another plan', () => {
    const { view, server, close } = setup();
    act(() => server().onError?.({ code: 'common.forbidden' } as never));
    expect(view.result.current).toEqual({ status: 'closed' });

    view.rerender({ id: 'p2' });
    expect(view.result.current).toEqual({ status: 'loading' });
    expect(close).toHaveBeenCalled();
  });
});
