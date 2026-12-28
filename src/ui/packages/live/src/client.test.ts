import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createLiveClient, type SubscriptionHandlers } from './client.ts';
import { FakeHub, stubAuth } from './testing.ts';

beforeEach(() => {
  vi.useFakeTimers();
});

afterEach(() => {
  vi.restoreAllMocks();
  vi.useRealTimers();
});

function setup(auth = stubAuth()) {
  const hub = new FakeHub();
  const onStatus = vi.fn();
  const onClosing = vi.fn();
  const client = createLiveClient({
    url: 'https://wp.test/hub/v1?v=1',
    auth,
    createConnection: hub.factory,
    onStatus,
    onClosing,
  });
  return { hub, client, auth, onStatus, onClosing };
}

function recorder() {
  const snapshots: { items: unknown[]; sequence: number; complete: boolean }[] = [];
  const deltas: { delta: unknown; sequence: number }[] = [];
  const resyncs: string[] = [];
  const errors: unknown[] = [];
  const handlers: SubscriptionHandlers<unknown, unknown> = {
    onSnapshot: (items, sequence, complete) => snapshots.push({ items, sequence, complete }),
    onDelta: (delta, sequence) => deltas.push({ delta, sequence }),
    onResync: (reason) => resyncs.push(reason),
    onError: (error) => errors.push(error),
  };
  return { snapshots, deltas, resyncs, errors, handlers };
}

describe('live client', () => {
  it('UIC-U-012 a chunked snapshot is delivered in order and complete is set on the last chunk', async () => {
    const { hub, client } = setup();
    await client.start();
    const seen = recorder();
    client.subscribe('devices', { ids: ['a'] }, seen.handlers);
    await vi.advanceTimersByTimeAsync(0);

    hub.snapshot('s1', 10, [['a']], 0, 3);
    hub.snapshot('s1', 10, [['b']], 1, 3);
    expect(seen.snapshots.at(-1)?.complete).toBe(false);
    hub.snapshot('s1', 10, [['c']], 2, 3);

    expect(seen.snapshots.map((s) => [s.items, s.complete])).toEqual([
      [[['a']], false],
      [[['b']], false],
      [[['c']], true],
    ]);
    expect(hub.calls('Subscribe')[0]).toEqual([
      { Topic: 'devices', Filter: '{"ids":["a"]}', ResumeFrom: null, ClientSubscriptionId: 's1', FeedEpoch: null },
    ]);
  });

  it('UIC-U-013 deltas with a sequence not above the last applied are ignored', async () => {
    const { hub, client } = setup();
    await client.start();
    const seen = recorder();
    const subscription = client.subscribe('devices', {}, seen.handlers);
    await vi.advanceTimersByTimeAsync(0);
    hub.snapshot('s1', 10, [], 0, 1);

    hub.delta('s1', 11, [['x']]);
    hub.delta('s1', 11, [['dup']]);
    hub.delta('s1', 10, [['old']]);
    hub.delta('s1', 12, [['y']]);

    expect(seen.deltas.map((d) => [d.delta, d.sequence])).toEqual([
      [['x'], 11],
      [['y'], 12],
    ]);
    expect(subscription.lastSequence).toBe(12);
  });

  describe('UIC-U-063 deltas out of order', () => {
    const outOfOrder = async () => {
      const warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined);
      const { hub, client } = setup();
      await client.start();
      const seen = recorder();
      client.subscribe('devices', {}, seen.handlers);
      await vi.advanceTimersByTimeAsync(0);
      hub.snapshot('s1', 10, [['old']], 0, 1);
      return { hub, client, seen, warn };
    };
    const breakOrder = (hub: FakeHub, sequence: number) => {
      hub.delta('s1', sequence + 1, [['late']]);
      hub.delta('s1', sequence, [['overtaken']]);
    };

    it('UIC-U-063 a burst asks once for a fresh snapshot, and what is shown stays until it arrives', async () => {
      const { hub, client, seen, warn } = await outOfOrder();

      hub.delta('s1', 20, [['x']]);
      for (let sequence = 11; sequence < 20; sequence++) {
        hub.delta('s1', sequence, [['overtaken']]);
      }
      await vi.advanceTimersByTimeAsync(0);

      expect(hub.calls('Subscribe')).toHaveLength(2);
      expect(hub.calls('Subscribe')[1]?.[0]).toMatchObject({ ClientSubscriptionId: 's1', ResumeFrom: null });
      expect(seen.resyncs).toEqual([]);
      expect(client.outOfOrderResyncs).toBe(1);
      expect(warn).toHaveBeenCalledTimes(1);

      hub.snapshot('s1', 20, [['fresh']], 0, 1);
      hub.delta('s1', 21, [['after']]);
      await vi.advanceTimersByTimeAsync(300_000);
      expect(seen.snapshots.at(-1)?.items).toEqual([['fresh']]);
      expect(seen.deltas.map((d) => d.sequence)).toEqual([20, 21]);
      expect(seen.resyncs).toEqual([]);
      expect(hub.calls('Subscribe')).toHaveLength(2);
    });

    it('UIC-U-063 a delta the snapshot already holds is normal and asks for nothing', async () => {
      const { hub, client } = await outOfOrder();

      hub.delta('s1', 9, [['held']]);
      hub.delta('s1', 10, [['held']]);
      await vi.advanceTimersByTimeAsync(300_000);

      expect(hub.calls('Subscribe')).toHaveLength(1);
      expect(client.outOfOrderResyncs).toBe(0);
    });

    it('UIC-U-063 a server that keeps breaking the order is asked at growing intervals, per subscription', async () => {
      const { hub, client } = await outOfOrder();
      client.subscribe('aggregates', {}, recorder().handlers);
      await vi.advanceTimersByTimeAsync(0);
      const asked = () =>
        hub.calls('Subscribe').filter((c) => (c[0] as { Topic: string }).Topic === 'devices').length - 1;

      // One fault every 500 ms for a minute: at 0, 2, 7, 17 and 47 s, not 120 times.
      let sequence = 100;
      for (let elapsed = 0; elapsed < 60_000; elapsed += 500) {
        breakOrder(hub, (sequence += 10));
        await vi.advanceTimersByTimeAsync(0);
        hub.snapshot('s1', (sequence += 10), [['fresh']], 0, 1);
        await vi.advanceTimersByTimeAsync(500);
      }
      expect(asked()).toBe(5);

      // Another subscription has its own back-off, and a quiet minute ends this one's.
      hub.snapshot('s2', 1, [], 0, 1);
      hub.delta('s2', 3, [['late']]);
      hub.delta('s2', 2, [['overtaken']]);
      await vi.advanceTimersByTimeAsync(0);
      expect(hub.calls('Subscribe').at(-1)?.[0]).toMatchObject({ Topic: 'aggregates', ResumeFrom: null });
      await vi.advanceTimersByTimeAsync(120_000);
      const before = asked();
      breakOrder(hub, 100_000);
      await vi.advanceTimersByTimeAsync(0);
      expect(asked()).toBe(before + 1);
    });

    it('UIC-U-063 a failed request is repeated after the back-off', async () => {
      const { hub, seen } = await outOfOrder();
      hub.answers.set('Subscribe', () => ({
        SubscriptionId: 's1',
        Resumed: false,
        Sequence: 0,
        Error: { Code: 'common.unavailable' },
      }));
      breakOrder(hub, 20);
      await vi.advanceTimersByTimeAsync(0);
      expect(hub.calls('Subscribe')).toHaveLength(2);
      expect(seen.errors).toHaveLength(1);

      hub.answers.delete('Subscribe');
      await vi.advanceTimersByTimeAsync(2_000);
      expect(hub.calls('Subscribe')).toHaveLength(3);
      hub.snapshot('s1', 30, [['fresh']], 0, 1);
      await vi.advanceTimersByTimeAsync(300_000);
      expect(hub.calls('Subscribe')).toHaveLength(3);
    });

    it('UIC-U-063 a fault between the fresh snapshot and the answer is not forgotten', async () => {
      const { hub } = await outOfOrder();
      hub.answers.set('Subscribe', () => {
        hub.answers.delete('Subscribe');
        hub.snapshot('s1', 30, [['fresh']], 0, 1);
        breakOrder(hub, 40);
        return { SubscriptionId: 's1', Resumed: false, Sequence: 30, Error: null };
      });
      breakOrder(hub, 20);
      await vi.advanceTimersByTimeAsync(0);
      expect(hub.calls('Subscribe')).toHaveLength(2);

      await vi.advanceTimersByTimeAsync(2_000);
      expect(hub.calls('Subscribe')).toHaveLength(3);
    });

    it('UIC-U-063 a fault still waiting when the connection drops is answered with a snapshot, not a resume', async () => {
      const { hub } = await outOfOrder();
      breakOrder(hub, 20);
      await vi.advanceTimersByTimeAsync(0);
      hub.snapshot('s1', 30, [['fresh']], 0, 1);
      breakOrder(hub, 40); // waits for its 2 s

      hub.dropAndReconnect();
      await vi.advanceTimersByTimeAsync(0);
      expect(hub.calls('Subscribe').at(-1)?.[0]).toMatchObject({ ResumeFrom: null });
      hub.snapshot('s1', 50, [['fresh']], 0, 1);
      await vi.advanceTimersByTimeAsync(300_000);
      expect(hub.calls('Subscribe')).toHaveLength(3);
    });
  });

  it('UIC-U-014 a reconnect resubscribes every subscription with ResumeFrom = lastSequence', async () => {
    const { hub, client, onStatus } = setup();
    await client.start();
    const first = recorder();
    const second = recorder();
    client.subscribe('devices', { ids: ['a'] }, first.handlers);
    client.subscribe('aggregates', {}, second.handlers);
    await vi.advanceTimersByTimeAsync(0);
    hub.snapshot('s1', 10, [], 0, 1);
    hub.delta('s1', 14, [['x']]);

    hub.dropAndReconnect();
    await vi.advanceTimersByTimeAsync(0);

    const resumed = hub
      .calls('Subscribe')
      .slice(2)
      .map((args) => args[0]);
    expect(resumed).toEqual([
      { Topic: 'devices', Filter: '{"ids":["a"]}', ResumeFrom: 14, ClientSubscriptionId: 's1', FeedEpoch: 'epoch-1' },
      { Topic: 'aggregates', Filter: '{}', ResumeFrom: null, ClientSubscriptionId: 's2', FeedEpoch: null },
    ]);
    expect(first.resyncs).toEqual([]);
    expect(onStatus.mock.calls.map((c) => c[0])).toEqual(['connecting', 'connected', 'reconnecting', 'connected']);
  });

  it('UIC-U-014 a reconnect served by another node (other feed epoch) is not resumed: snapshot (CLU-U-058)', async () => {
    const { hub, client } = setup();
    await client.start();
    const seen = recorder();
    client.subscribe('devices', {}, seen.handlers);
    await vi.advanceTimersByTimeAsync(0);
    hub.snapshot('s1', 10, [], 0, 1);
    hub.delta('s1', 14, [['x']]);

    hub.feedEpoch = 'epoch-2';
    hub.dropAndReconnect();
    await vi.advanceTimersByTimeAsync(0);
    hub.snapshot('s1', 3, [['fresh']], 0, 1);
    hub.delta('s1', 4, [['after']]);

    expect(hub.calls('Subscribe').at(-1)?.[0]).toMatchObject({ ResumeFrom: 14, FeedEpoch: 'epoch-1' });
    expect(seen.resyncs).toEqual(['notResumed']);
    expect(seen.snapshots.at(-1)).toMatchObject({ items: [['fresh']], sequence: 3, complete: true });
    expect(seen.deltas.at(-1)).toMatchObject({ delta: ['after'], sequence: 4 });
  });

  it('UIC-U-014 a reconnect the server cannot resume clears the subscriber and waits for a new snapshot', async () => {
    const { hub, client } = setup();
    await client.start();
    const seen = recorder();
    client.subscribe('devices', {}, seen.handlers);
    await vi.advanceTimersByTimeAsync(0);
    hub.delta('s1', 5, [['x']]);
    hub.answers.set('Subscribe', (request) => ({
      SubscriptionId: (request as { ClientSubscriptionId: string }).ClientSubscriptionId,
      Resumed: false,
      Sequence: 50,
      Error: null,
    }));

    hub.dropAndReconnect();
    await vi.advanceTimersByTimeAsync(0);
    hub.snapshot('s1', 50, [['fresh']], 0, 1);

    expect(seen.resyncs).toEqual(['notResumed']);
    expect(seen.snapshots.at(-1)).toMatchObject({ items: [['fresh']], sequence: 50, complete: true });
  });

  it('UIC-U-014 a fresh snapshot sent before the answer to a resume is kept, the old state dropped before it', async () => {
    const { hub, client } = setup();
    await client.start();
    const order: string[] = [];
    client.subscribe(
      'devices',
      {},
      {
        onSnapshot: (items) => order.push(`snapshot ${JSON.stringify(items)}`),
        onDelta: (delta) => order.push(`delta ${JSON.stringify(delta)}`),
        onResync: (reason) => order.push(`resync ${reason}`),
      },
    );
    await vi.advanceTimersByTimeAsync(0);
    hub.delta('s1', 5, [['x']]);

    // The server's order (a restarted node): the snapshot goes out while Subscribe runs, the answer after it.
    hub.answers.set('Subscribe', (request) => {
      const id = (request as { ClientSubscriptionId: string }).ClientSubscriptionId;
      hub.snapshot(id, 3, [['fresh']], 0, 1);
      return { SubscriptionId: id, Resumed: false, Sequence: 3, Error: null };
    });
    hub.dropAndReconnect();
    await vi.advanceTimersByTimeAsync(0);
    hub.delta('s1', 4, [['after']]);

    expect(order).toEqual(['delta ["x"]', 'resync notResumed', 'snapshot [["fresh"]]', 'delta ["after"]']);
  });

  it('UIC-U-015 Resync clears the subscription state and accepts the new snapshot at a lower sequence', async () => {
    const { hub, client } = setup();
    await client.start();
    const seen = recorder();
    const subscription = client.subscribe('devices', {}, seen.handlers);
    await vi.advanceTimersByTimeAsync(0);
    hub.snapshot('s1', 10, [['a']], 0, 1);
    hub.delta('s1', 20, [['x']]);

    hub.push('Resync', { SubscriptionId: 's1', Reason: 'overflow' });

    expect(seen.resyncs).toEqual(['overflow']);
    expect(subscription.lastSequence).toBe(0);
    hub.snapshot('s1', 5, [['again']], 0, 1);
    hub.delta('s1', 6, [['after']]);
    expect(seen.snapshots.at(-1)).toMatchObject({ items: [['again']], sequence: 5 });
    expect(seen.deltas.at(-1)).toMatchObject({ delta: ['after'], sequence: 6 });
  });

  it('UIC-U-083 a node that dropped updates is told once for each time, another resync is not that', async () => {
    const hub = new FakeHub();
    const onSlow = vi.fn();
    const client = createLiveClient({
      url: 'https://wp.test',
      auth: stubAuth(),
      createConnection: hub.factory,
      onSlow,
    });
    await client.start();
    client.subscribe('devices', {}, recorder().handlers);
    await vi.advanceTimersByTimeAsync(0);
    hub.push('Resync', { SubscriptionId: 's1', Reason: 'rightsChanged' });
    expect(onSlow).not.toHaveBeenCalled();
    hub.push('Resync', { SubscriptionId: 's1', Reason: 'overflow' });
    expect(onSlow).toHaveBeenCalledTimes(1);
  });

  it('UIC-U-064 a subscription ended because the right was lost is reported and not asked for again', async () => {
    const { hub, client } = setup();
    await client.start();
    const seen = recorder();
    const subscription = client.subscribe('hosts', {}, seen.handlers);
    await vi.advanceTimersByTimeAsync(0);
    hub.snapshot('s1', 10, [['a']], 0, 1);
    const asked = () => hub.invocations.filter((i) => i.method === 'Subscribe').length;

    hub.push('Resync', { SubscriptionId: 's1', Reason: 'common.forbidden' });
    await vi.advanceTimersByTimeAsync(120_000);

    expect(seen.resyncs).toEqual(['common.forbidden']);
    expect(seen.errors).toMatchObject([{ code: 'common.forbidden' }]);
    expect(asked()).toBe(1);
    await subscription.close();
    expect(hub.invocations.filter((i) => i.method === 'Unsubscribe')).toHaveLength(0);
  });

  it('UIC-U-067 a change of rights is told once, however many open lists the server says it for', async () => {
    const { hub, client } = setup();
    await client.start();
    const told = vi.fn();
    const stop = client.onRightsChanged?.(told);
    client.subscribe('devices', {}, recorder().handlers);
    client.subscribe('aggregates', {}, recorder().handlers);
    await vi.advanceTimersByTimeAsync(0);

    hub.push('Resync', { SubscriptionId: 's1', Reason: 'overflow' });
    await vi.advanceTimersByTimeAsync(1000);
    expect(told).not.toHaveBeenCalled();

    hub.push('Resync', { SubscriptionId: 's1', Reason: 'rightsChanged' });
    hub.push('Resync', { SubscriptionId: 's2', Reason: 'common.forbidden' });
    await vi.advanceTimersByTimeAsync(1000);
    expect(told).toHaveBeenCalledTimes(1);

    stop?.();
    hub.push('Resync', { SubscriptionId: 's1', Reason: 'rightsChanged' });
    await vi.advanceTimersByTimeAsync(1000);
    expect(told).toHaveBeenCalledTimes(1);
  });

  it('UIC-U-016 Closing sessionRevoked stops reconnecting and notifies the app', async () => {
    const { hub, client, onClosing, onStatus } = setup();
    await client.start();

    hub.push('Closing', { Reason: 'sessionRevoked' });
    hub.close();
    await vi.advanceTimersByTimeAsync(120_000);

    expect(onClosing).toHaveBeenCalledWith('sessionRevoked');
    expect(hub.starts).toBe(1);
    expect(hub.stops).toBeGreaterThan(0);
    expect(client.status).toBe('disconnected');
    expect(onStatus).toHaveBeenLastCalledWith('disconnected');
  });

  it('UIC-U-017 Closing tokenExpired refreshes the token and then reconnects', async () => {
    const { hub, client, auth } = setup();
    await client.start();

    hub.push('Closing', { Reason: 'tokenExpired' });
    hub.close();
    await vi.advanceTimersByTimeAsync(0);

    expect(auth.refreshes).toBe(1);
    expect(hub.starts).toBe(2);
    expect(client.status).toBe('connected');
  });

  it('UIC-U-017 Closing overloaded reconnects with the back-off delays', async () => {
    const { hub, client } = setup();
    await client.start();
    const failing = vi
      .spyOn(hub, 'start')
      .mockRejectedValueOnce(new Error('down'))
      .mockRejectedValueOnce(new Error('down'));

    hub.push('Closing', { Reason: 'overloaded' });
    hub.close();
    await vi.advanceTimersByTimeAsync(1_999);
    expect(failing).toHaveBeenCalledTimes(1); // attempt 0 after 0 ms failed, attempt 1 waits 2 s
    await vi.advanceTimersByTimeAsync(1);
    expect(failing).toHaveBeenCalledTimes(2);
    await vi.advanceTimersByTimeAsync(5_000);
    expect(failing).toHaveBeenCalledTimes(3);
    expect(client.status).toBe('connected');
  });

  it('UIC-U-018 RenewToken is sent at 80 % of the token lifetime', async () => {
    const auth = stubAuth({ accessExpiresAt: Date.now() + 600_000 });
    const { hub, client } = setup(auth);
    await client.start();

    await vi.advanceTimersByTimeAsync(479_999);
    expect(hub.calls('RenewToken')).toHaveLength(0);
    await vi.advanceTimersByTimeAsync(1);

    expect(hub.calls('RenewToken')).toEqual([['token-2']]);
    expect(auth.refreshes).toBe(1);
    // The next renewal is scheduled from the new token.
    await vi.advanceTimersByTimeAsync(480_000);
    expect(hub.calls('RenewToken')).toHaveLength(2);
  });

  it('UIC-U-019 the server time offset is computed from Ping', async () => {
    const { hub, client } = setup();
    hub.serverTime = () => Date.now() + 2_500;

    await client.start();

    expect(hub.calls('Ping')).toHaveLength(1);
    expect(client.serverTimeOffsetMs).toBe(2_500);
  });

  it('UIC-U-012 a subscription error is reported to its handlers and the subscription can be updated and closed', async () => {
    const { hub, client } = setup();
    await client.start();
    const seen = recorder();
    hub.answers.set('Subscribe', () => ({
      SubscriptionId: 's1',
      Resumed: false,
      Sequence: 0,
      Error: {
        Code: 'api.live.filter_invalid',
        Args: {},
        Fields: [{ Path: '/ids', Code: 'common.value_invalid_format', Args: {} }],
      },
    }));
    const subscription = client.subscribe('devices', { ids: 'nope' }, seen.handlers);
    await vi.advanceTimersByTimeAsync(0);

    expect(seen.errors).toMatchObject([{ code: 'api.live.filter_invalid', fieldErrors: [{ path: '/ids' }] }]);

    hub.answers.delete('Subscribe');
    await subscription.update({ ids: [] });
    expect(hub.calls('Subscribe')).toHaveLength(2);
    await subscription.close();
    hub.snapshot('s1', 1, [['late']], 0, 1);
    expect(seen.snapshots).toHaveLength(0);
  });
});
