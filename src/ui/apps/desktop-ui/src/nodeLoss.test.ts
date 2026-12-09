import { createLiveStatusFeed } from '@watchpoint/operation';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { watchNodeLoss } from './nodeLoss.ts';

describe('node loss', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it('DSK-U-002 asks the shell to fail over after 30 s without live stream and REST', async () => {
    const feed = createLiveStatusFeed('connected');
    const failover = vi.fn(() => Promise.resolve());
    let restUp = true;
    const stop = watchNodeLoss({ feed, restAlive: () => Promise.resolve(restUp), failover });
    feed.set('reconnecting');
    await vi.advanceTimersByTimeAsync(30_000);
    expect(failover).not.toHaveBeenCalled();
    restUp = false;
    await vi.advanceTimersByTimeAsync(29_999);
    expect(failover).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    expect(failover).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(120_000);
    expect(failover).toHaveBeenCalledTimes(1);
    stop();
  });

  it('DSK-U-002 a reconnect within 30 s cancels the failover', async () => {
    const feed = createLiveStatusFeed('connected');
    const failover = vi.fn(() => Promise.resolve());
    const stop = watchNodeLoss({ feed, restAlive: () => Promise.reject(new Error('down')), failover });
    feed.set('reconnecting');
    await vi.advanceTimersByTimeAsync(20_000);
    feed.set('connected');
    await vi.advanceTimersByTimeAsync(60_000);
    expect(failover).not.toHaveBeenCalled();
    stop();
    feed.set('disconnected');
    await vi.advanceTimersByTimeAsync(60_000);
    expect(failover).not.toHaveBeenCalled();
  });
});
