import { encode } from '@msgpack/msgpack';
import { act, renderHook } from '@testing-library/react';
import type { ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from 'vitest';
import type { LiveClient, SubscriptionHandlers } from './client.ts';
import { createDeviceStateManager, type DeviceStateManager } from './devices.ts';
import { DeviceStateProvider, useAggregates, useDeviceStates } from './hooks.ts';

beforeEach(() => {
  vi.useFakeTimers();
});

afterEach(() => {
  vi.useRealTimers();
});

interface Recorded {
  topic: string;
  filter: { ids?: string[]; scopes?: { kind: string; id: string }[] };
  handlers: SubscriptionHandlers<unknown, unknown>;
  update: Mock<(filter: unknown) => Promise<void>>;
  close: Mock<() => Promise<void>>;
}

function setup() {
  const subscriptions: Recorded[] = [];
  const client: Pick<LiveClient, 'subscribe'> = {
    subscribe: <TItem, TDelta>(topic: string, filter: unknown, handlers: SubscriptionHandlers<TItem, TDelta>) => {
      const recorded: Recorded = {
        topic,
        filter: filter as Recorded['filter'],
        handlers: handlers as SubscriptionHandlers<unknown, unknown>,
        update: vi.fn((next: unknown): Promise<void> => {
          recorded.filter = next as Recorded['filter'];
          return Promise.resolve();
        }),
        close: vi.fn((): Promise<void> => Promise.resolve()),
      };
      subscriptions.push(recorded);
      return { update: recorded.update, close: recorded.close, lastSequence: 0 };
    },
  };
  const frames: (() => void)[] = [];
  const manager = createDeviceStateManager({ client, requestFrame: (callback) => frames.push(callback) });
  const runFrame = () => {
    act(() => {
      frames.splice(0).forEach((callback) => {
        callback();
      });
    });
  };
  const wrapper = ({ children }: { children: ReactNode }) => (
    <DeviceStateProvider manager={manager as DeviceStateManager}>{children}</DeviceStateProvider>
  );
  return { subscriptions, manager, frames, runFrame, wrapper };
}

const ids = (count: number, prefix = 'd') =>
  Array.from({ length: count }, (_, i) => `${prefix}${String(i).padStart(5, '0')}`);

/** A device snapshot item as the server writes it (positional array). */
const deviceItem = (id: string, overall = 'normal') => [
  id,
  `Door ${id}`,
  'device',
  'ac.door',
  '1.0.0',
  overall,
  overall,
  null,
  false,
  ['online', [], null, null, null],
  new Map([['doorPosition', ['{"k":"enum","v":"closed"}', 'good', null, null, null, 1]]]),
  1,
  [new Date('2026-11-03T09:00:00Z'), 0],
];

const deltaItem = (id: string, seq: number, overall: string | null = null) => [
  id,
  seq,
  new Map([['doorPosition', ['{"k":"enum","v":"open"}', 'good', null, null, null, seq]]]),
  null,
  overall,
  null,
];

describe('device state store', () => {
  it('UIC-U-020 interest is debounced and subscriptions are chunked to at most 2,000 ids', async () => {
    const { subscriptions, wrapper } = setup();
    const first = renderHook(() => useDeviceStates(ids(1_500)), { wrapper });
    await vi.advanceTimersByTimeAsync(50);
    const second = renderHook(() => useDeviceStates(ids(1_500, 'e')), { wrapper });

    await vi.advanceTimersByTimeAsync(99);
    expect(subscriptions).toHaveLength(0);
    await vi.advanceTimersByTimeAsync(100);

    expect(subscriptions.map((s) => s.topic)).toEqual(['devices', 'devices']);
    const sizes = subscriptions.map((s) => s.filter.ids?.length ?? 0);
    expect(sizes.reduce((a, b) => a + b, 0)).toBe(3_000);
    expect(Math.max(...sizes)).toBeLessThanOrEqual(2_000);
    expect(sizes).toEqual([2_000, 1_000]);
    first.unmount();
    second.unmount();
  });

  it('UIC-U-021 ids nobody needs any more are unsubscribed after the 5 s grace', async () => {
    const { subscriptions, wrapper } = setup();
    const view = renderHook(({ list }) => useDeviceStates(list), { wrapper, initialProps: { list: ['a', 'b'] } });
    await vi.advanceTimersByTimeAsync(100);
    expect(subscriptions[0]?.filter.ids).toEqual(['a', 'b']);

    view.rerender({ list: ['a'] });
    await vi.advanceTimersByTimeAsync(4_900);
    expect(subscriptions[0]?.update).not.toHaveBeenCalledWith({ ids: ['a'] });
    // Coming back inside the grace period keeps the subscription untouched.
    view.rerender({ list: ['a', 'b'] });
    await vi.advanceTimersByTimeAsync(10_000);
    expect(subscriptions).toHaveLength(1);
    expect(subscriptions[0]?.filter.ids).toEqual(['a', 'b']);

    view.rerender({ list: ['a'] });
    await vi.advanceTimersByTimeAsync(5_000 + 100);
    expect(subscriptions[0]?.update).toHaveBeenLastCalledWith({ ids: ['a'] });

    view.unmount();
    await vi.advanceTimersByTimeAsync(5_000 + 100);
    expect(subscriptions[0]?.close).toHaveBeenCalledTimes(1);
  });

  it('UIC-U-022 updates are batched per animation frame: 100 deltas render once', async () => {
    const { subscriptions, wrapper, runFrame } = setup();
    let renders = 0;
    const view = renderHook(
      () => {
        renders += 1;
        return useDeviceStates(['d1']);
      },
      { wrapper },
    );
    await vi.advanceTimersByTimeAsync(100);
    const handlers = subscriptions[0]?.handlers;
    handlers?.decodeSnapshotItem?.(deviceItem('d1'));
    const decode = (items: unknown[][], f?: (raw: readonly unknown[]) => unknown) => items.map((i) => f?.(i));
    handlers?.onSnapshot(decode([deviceItem('d1')], handlers.decodeSnapshotItem), 1, true);
    runFrame();
    const before = renders;

    for (let seq = 2; seq < 102; seq++) {
      handlers?.onDelta(handlers.decodeDeltaItem?.(deltaItem('d1', seq, seq === 101 ? 'alarm' : null) as never), seq);
    }
    expect(renders).toBe(before);
    runFrame();

    expect(renders).toBe(before + 1);
    const state = view.result.current.get('d1');
    expect(state?.overall).toBe('alarm');
    expect(state?.sequence).toBe(101);
    expect(state?.properties['doorPosition']?.value).toEqual({ k: 'enum', v: 'open' });
    expect(state?.effectiveQuality('doorPosition')).toBe('good');
  });

  it('UIC-U-022 the wire format is decoded: the raw MessagePack items of a snapshot become device states', async () => {
    const { subscriptions, wrapper, runFrame } = setup();
    const view = renderHook(() => useDeviceStates(['d1']), { wrapper });
    await vi.advanceTimersByTimeAsync(100);
    const handlers = subscriptions[0]?.handlers;
    const { decodeItems } = await import('./decode.ts');

    const items = decodeItems(encode([deviceItem('d1', 'warning')])).map((raw) => handlers?.decodeSnapshotItem?.(raw));
    handlers?.onSnapshot(items, 1, true);
    runFrame();

    const state = view.result.current.get('d1');
    expect(state).toMatchObject({
      id: 'd1',
      typeId: 'ac.door',
      overall: 'warning',
      updatedAt: '2026-11-03T09:00:00.000Z',
    });
    expect(state?.isStale).toBe(false);
  });

  it('UIC-U-122 the time of the last change is the one the node sends with a change', async () => {
    const { subscriptions, wrapper, runFrame } = setup();
    const view = renderHook(() => useDeviceStates(['d1']), { wrapper });
    await vi.advanceTimersByTimeAsync(100);
    const handlers = subscriptions[0]?.handlers;
    const delta = (...raw: unknown[]) => {
      handlers?.onDelta(handlers.decodeDeltaItem?.(raw as never), raw[1] as number);
      runFrame();
      return view.result.current.get('d1')?.updatedAt;
    };
    handlers?.onSnapshot([handlers.decodeSnapshotItem?.(deviceItem('d1') as never)], 1, true);
    runFrame();

    const at = new Date('2026-11-03T09:05:00Z');
    expect(delta(...deltaItem('d1', 2), [at, 0])).toBe('2026-11-03T09:05:00.000Z');
    // A node of the version before sends none.
    expect(delta(...deltaItem('d1', 3))).toBe('2026-11-03T09:05:00.000Z');
  });

  it('UIC-U-023 useAggregates subscribes and updates counts', async () => {
    const { subscriptions, wrapper, runFrame } = setup();
    const scopes = [{ kind: 'location', id: 'AAAA-1' }];
    const view = renderHook(() => useAggregates(scopes), { wrapper });
    await vi.advanceTimersByTimeAsync(100);
    expect(subscriptions[0]).toMatchObject({ topic: 'aggregates', filter: { scopes } });
    const handlers = subscriptions[0]?.handlers;

    handlers?.onSnapshot(
      [
        handlers.decodeSnapshotItem?.([
          'location',
          'aaaa-1',
          12,
          new Map([
            ['normal', 10],
            ['alarm', 2],
          ]),
        ]),
      ],
      1,
      true,
    );
    runFrame();
    expect(view.result.current.get('location:aaaa-1')).toEqual({
      kind: 'location',
      scopeId: 'aaaa-1',
      total: 12,
      byState: { normal: 10, alarm: 2 },
    });

    handlers?.onDelta(
      handlers.decodeDeltaItem?.([
        'location',
        'aaaa-1',
        12,
        new Map([
          ['normal', 9],
          ['alarm', 3],
        ]),
      ]),
      2,
    );
    runFrame();
    expect(view.result.current.get('location:aaaa-1')?.byState).toEqual({ normal: 9, alarm: 3 });
  });
});
