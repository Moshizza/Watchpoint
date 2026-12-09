import type { WindowChannel } from '../platform.ts';

/**
 * Which window of a client instance plays the alarm sounds (UIO §9): one leader among the open windows, chosen over a
 * broadcast channel (`BroadcastChannel` on web; the desktop adapter may supply its IPC channel instead). The oldest
 * window alive leads; a window that stops sending heartbeats is forgotten, so the next oldest takes over.
 */
export type LeaderChannel = WindowChannel;

interface Hello {
  type: 'hello' | 'alive' | 'bye';
  id: string;
  since: number;
}

const isHello = (value: unknown): value is Hello =>
  value !== null &&
  typeof value === 'object' &&
  typeof (value as Hello).id === 'string' &&
  typeof (value as Hello).since === 'number' &&
  ['hello', 'alive', 'bye'].includes((value as Hello).type);

export interface SoundLeader {
  isLeader(): boolean;
  /** Called whenever leadership may have changed. */
  subscribe(listener: () => void): () => void;
  dispose(): void;
}

export interface SoundLeaderOptions {
  channel: LeaderChannel | undefined;
  id?: string;
  now?: () => number;
  heartbeatMs?: number;
}

export function createSoundLeader(options: SoundLeaderOptions): SoundLeader {
  const now = options.now ?? (() => Date.now());
  const heartbeat = options.heartbeatMs ?? 2000;
  const me: Hello = { type: 'hello', id: options.id ?? Math.random().toString(36).slice(2), since: now() };
  const peers = new Map<string, { since: number; seen: number }>();
  const listeners = new Set<() => void>();
  const channel = options.channel;
  const older = (a: { since: number; id: string }, b: { since: number; id: string }) =>
    a.since < b.since || (a.since === b.since && a.id < b.id);
  const leading = () => {
    for (const [id, peer] of peers) {
      if (older({ id, since: peer.since }, me)) {
        return false;
      }
    }
    return true;
  };
  let was = leading();
  const changed = () => {
    const is = leading();
    if (is !== was) {
      was = is;
      for (const listener of listeners) {
        listener();
      }
    }
  };
  const onMessage = (event: { data: unknown }) => {
    const message = event.data;
    if (!isHello(message) || message.id === me.id) {
      return;
    }
    if (message.type === 'bye') {
      peers.delete(message.id);
    } else {
      const known = peers.has(message.id);
      peers.set(message.id, { since: message.since, seen: now() });
      if (message.type === 'hello' && !known) {
        // Answer a newcomer so it learns about this window at once.
        channel?.postMessage({ ...me, type: 'alive' });
      }
    }
    changed();
  };
  channel?.addEventListener('message', onMessage);
  channel?.postMessage(me);
  const timer =
    channel === undefined
      ? undefined
      : setInterval(() => {
          channel.postMessage({ ...me, type: 'alive' });
          const limit = now() - heartbeat * 3;
          for (const [id, peer] of peers) {
            if (peer.seen < limit) {
              peers.delete(id);
            }
          }
          changed();
        }, heartbeat);
  return {
    isLeader: leading,
    subscribe(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    dispose() {
      if (timer !== undefined) {
        clearInterval(timer);
      }
      channel?.postMessage({ ...me, type: 'bye' });
      channel?.removeEventListener('message', onMessage);
      channel?.close?.();
      listeners.clear();
    },
  };
}

const channelName = 'watchpoint.alarm-sound';

/** The platform's window channel, else a `BroadcastChannel` where the runtime has one. */
export function leaderChannel(platform: { windowChannel?(name: string): WindowChannel }): LeaderChannel | undefined {
  if (platform.windowChannel !== undefined) {
    return platform.windowChannel(channelName);
  }
  return typeof BroadcastChannel === 'function' ? new BroadcastChannel(channelName) : undefined;
}
