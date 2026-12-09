import { EventEmitter } from 'node:events';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { OfflineRetry } from '../connect/OfflineRetry.ts';
import { acquireSingleInstance } from './SingleInstance.ts';
import { memoryJsonFiles } from './files.ts';
import { machinePolicyFile, policyAllowsDevTools, policyFiles, userDataOverride } from './policy.ts';

function fakeApp(lock: boolean) {
  const emitter = new EventEmitter();
  const app = {
    quits: 0,
    locks: 0,
    requestSingleInstanceLock: () => {
      app.locks++;
      return lock;
    },
    quit: () => {
      app.quits++;
    },
    on: (event: string, listener: () => void) => emitter.on(event, listener),
  };
  return { app, emitter };
}

function fakeWindow(minimized: boolean) {
  const calls: string[] = [];
  return {
    calls,
    isMinimized: () => minimized,
    restore: () => calls.push('restore'),
    show: () => calls.push('show'),
    focus: () => calls.push('focus'),
  };
}

describe('single instance', () => {
  it('DSK-U-016 a second launch focuses the existing window', () => {
    const { app, emitter } = fakeApp(true);
    const window = fakeWindow(true);
    expect(acquireSingleInstance(app, ['electron', '.'], () => window)).toBe(true);
    emitter.emit('second-instance');
    expect(window.calls).toEqual(['restore', 'show', 'focus']);
  });

  it('DSK-U-016 the second process quits; --new-instance skips the lock', () => {
    const second = fakeApp(false);
    expect(acquireSingleInstance(second.app, ['watchpoint'], () => undefined)).toBe(false);
    expect(second.app.quits).toBe(1);
    const kiosk = fakeApp(false);
    expect(acquireSingleInstance(kiosk.app, ['watchpoint', '--new-instance'], () => undefined)).toBe(true);
    expect(kiosk.app.locks).toBe(0);
  });
});

describe('offline page', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
  });
  const timers = {
    setTimeout: (cb: () => void, ms: number) => setTimeout(cb, ms),
    clearTimeout: (h: unknown) => clearTimeout(h as never),
    now: () => Date.now(),
  };

  it('DSK-U-017 retries automatically every 10 s until a node answers', async () => {
    let up = false;
    const attempt = vi.fn(() => Promise.resolve(up));
    const retry = new OfflineRetry({ attempt, timers });
    retry.start();
    expect(retry.state.nextAttemptAt).toBe(Date.now() + 10_000);
    await vi.advanceTimersByTimeAsync(9_999);
    expect(attempt).toHaveBeenCalledTimes(0);
    await vi.advanceTimersByTimeAsync(1);
    expect(attempt).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(10_000);
    expect(attempt).toHaveBeenCalledTimes(2);
    up = true;
    await vi.advanceTimersByTimeAsync(10_000);
    expect(attempt).toHaveBeenCalledTimes(3);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(attempt).toHaveBeenCalledTimes(3);
    expect(retry.state).toMatchObject({ attempts: 3, nextAttemptAt: undefined, attempting: false });
  });

  it('DSK-U-017 retry now restarts the countdown; stop cancels it', async () => {
    const attempt = vi.fn(() => Promise.resolve(false));
    const retry = new OfflineRetry({ attempt, timers });
    retry.start();
    await vi.advanceTimersByTimeAsync(6_000);
    expect(await retry.retryNow()).toBe(false);
    expect(attempt).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(9_000);
    expect(attempt).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(attempt).toHaveBeenCalledTimes(2);
    retry.stop();
    await vi.advanceTimersByTimeAsync(60_000);
    expect(attempt).toHaveBeenCalledTimes(2);
    expect(await retry.retryNow()).toBe(false);
  });
});

describe('launch flags', () => {
  it('DSK-U-020 --user-data-dir isolates the profile store; --profile-file comes before the machine policy', () => {
    expect(userDataOverride(['watchpoint', '--user-data-dir=/tmp/e2e-1'])).toBe('/tmp/e2e-1');
    expect(userDataOverride(['watchpoint', '--user-data-dir='])).toBeUndefined();
    expect(userDataOverride(['watchpoint'])).toBeUndefined();
    expect(policyFiles(['watchpoint', '--profile-file=/srv/p.json'], '/etc/watchpoint/desktop-profiles.json')).toEqual([
      '/srv/p.json',
      '/etc/watchpoint/desktop-profiles.json',
    ]);
    expect(machinePolicyFile('win32', 'D:\\ProgramData')).toContain('Watchpoint');
    expect(machinePolicyFile('linux')).toBe('/etc/watchpoint/desktop-profiles.json');
  });

  it('DSK-U-020 only the machine-wide policy file can allow DevTools', () => {
    const files = memoryJsonFiles({ '/etc/p.json': { allowDevTools: true }, '/srv/p.json': { allowDevTools: true } });
    expect(policyAllowsDevTools(files, '/etc/p.json')).toBe(true);
    expect(policyAllowsDevTools(memoryJsonFiles({ '/etc/p.json': { allowDevTools: 'yes' } }), '/etc/p.json')).toBe(
      false,
    );
    expect(policyAllowsDevTools(memoryJsonFiles(), '/etc/p.json')).toBe(false);
  });
});
