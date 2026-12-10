import { describe, expect, it, vi } from 'vitest';
import { browseSites, type BonjourLike, type FoundService } from './MdnsBrowser.ts';

function fakeBonjour(services: FoundService[], late: FoundService[] = []) {
  const calls: string[] = [];
  let onUp: ((service: FoundService) => void) | undefined;
  const bonjour: BonjourLike = {
    find: (options, up) => {
      calls.push(`find ${options.type}/${options.protocol}`);
      onUp = up;
      for (const service of services) {
        up(service);
      }
      return {
        stop: () => {
          calls.push('stop');
          onUp = undefined;
        },
      };
    },
    destroy: () => calls.push('destroy'),
  };
  return { bonjour, calls, announceLate: () => late.forEach((s) => onUp?.(s)) };
}

describe('site discovery (shell)', () => {
  it('DSK-U-027 mDNS browse lists services with TXT data', async () => {
    vi.useFakeTimers();
    try {
      const { bonjour, calls, announceLate } = fakeBonjour(
        [
          { name: 'wp1', host: 'wp1.local', port: 8443, txt: { site: 'North campus', node: 'wp1', v: '1' } },
          // Same node seen twice (IPv4 and IPv6 answers): listed once.
          { name: 'wp1', host: 'wp1.local.', port: 8443, txt: { site: 'North campus', node: 'wp1', v: '1' } },
          {
            name: 'wp2',
            port: 443,
            addresses: ['fe80::1', '192.168.1.20'],
            txt: { site: new TextEncoder().encode('North campus'), node: 'wp2', v: '1' },
          },
          { name: 'dev', host: 'devbox.local', port: 5080, txt: { site: 'Dev', node: 'devbox', v: '1', tls: '0' } },
          // Unusable: no host, bad port.
          { name: 'broken', port: 8443, addresses: ['fe80::2'] },
          { name: 'broken2', host: 'x.local', port: 0 },
        ],
        [{ name: 'wp3', host: 'wp3.local', port: 8443, txt: { site: 'South', node: 'wp3', v: '1' } }],
      );
      const result = browseSites(() => bonjour);
      vi.advanceTimersByTime(1_000);
      announceLate();
      await vi.advanceTimersByTimeAsync(2_000);
      const sites = await result;
      expect(calls).toEqual(['find watchpoint/tcp', 'stop', 'destroy']);
      expect(sites).toEqual([
        { name: 'dev', site: 'Dev', node: 'devbox', apiVersion: '1', url: 'http://devbox.local:5080' },
        { name: 'wp2', site: 'North campus', node: 'wp2', apiVersion: '1', url: 'https://192.168.1.20' },
        { name: 'wp1', site: 'North campus', node: 'wp1', apiVersion: '1', url: 'https://wp1.local:8443' },
        { name: 'wp3', site: 'South', node: 'wp3', apiVersion: '1', url: 'https://wp3.local:8443' },
      ]);
    } finally {
      vi.useRealTimers();
    }
  });

  it('DSK-U-027 browsing stops after 3 s and survives a failing network stack', async () => {
    vi.useFakeTimers();
    try {
      const { bonjour, calls } = fakeBonjour([]);
      const result = browseSites(() => bonjour);
      await vi.advanceTimersByTimeAsync(2_999);
      expect(calls).toEqual(['find watchpoint/tcp']);
      await vi.advanceTimersByTimeAsync(1);
      expect(await result).toEqual([]);
      expect(calls).toEqual(['find watchpoint/tcp', 'stop', 'destroy']);
    } finally {
      vi.useRealTimers();
    }
    const log = vi.fn();
    expect(
      await browseSites(
        () => {
          throw new Error('EADDRINUSE');
        },
        { log },
      ),
    ).toEqual([]);
    expect(log).toHaveBeenCalledWith('mdns: cannot browse (EADDRINUSE)');
  });
});
