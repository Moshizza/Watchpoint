import type { WindowChannel } from '../platform.ts';

/**
 * Which window of a client instance plays the alarm sounds (UIO §9): one leader among the open windows, chosen over a
 * broadcast channel (`BroadcastChannel` on web; the desktop adapter may supply its IPC channel instead). The window with
 * the lowest rank leads, of those the oldest. Each window asks the others now and then; one that did not answer three times is
 * forgotten. The answers count and not the time: a browser slows down the timers of a hidden tab, not its messages.
 */
export type LeaderChannel = WindowChannel;

interface Hello {
  type: 'hello' | 'ping' | 'alive' | 'bye';
  id: string;
  since: number;
  /** How fit the window is to lead, see `alarmRank`; 0 is best. */
  rank?: number;
}

const isHello = (value: unknown): value is Hello =>
  value !== null &&
  typeof value === 'object' &&
  typeof (value as Hello).id === 'string' &&
  typeof (value as Hello).since === 'number' &&
  ['hello', 'ping', 'alive', 'bye'].includes((value as Hello).type);

export interface SoundLeader {
  isLeader(): boolean;
  /** Called whenever leadership may have changed. */
  subscribe(listener: () => void): () => void;
  /** The rank changed: the other windows learn it at once. */
  update(): void;
  /** The page goes away: the others need not wait for its silence. */
  leave(): void;
  dispose(): void;
}

export interface SoundLeaderOptions {
  channel: LeaderChannel | undefined;
  id?: string;
  now?: () => number;
  heartbeatMs?: number;
  /** Read whenever it counts; 0 (best) when absent. */
  rank?: () => number;
}

const mostMissed = 3;

export function createSoundLeader(options: SoundLeaderOptions): SoundLeader {
  const now = options.now ?? (() => Date.now());
  const heartbeat = options.heartbeatMs ?? 2000;
  const rank = options.rank ?? (() => 0);
  const id = options.id ?? Math.random().toString(36).slice(2);
  const since = now();
  const say = (type: Hello['type']) => channel?.postMessage({ type, id, since, rank: rank() } satisfies Hello);
  const peers = new Map<string, { since: number; rank: number; missed: number }>();
  const listeners = new Set<() => void>();
  const channel = options.channel;
  const leading = () => {
    const mine = rank();
    for (const [other, peer] of peers) {
      const before = peer.rank - mine || peer.since - since || (other < id ? -1 : 1);
      if (before < 0) {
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
    if (!isHello(message) || message.id === id) {
      return;
    }
    if (message.type === 'bye') {
      peers.delete(message.id);
    } else {
      const known = peers.has(message.id);
      peers.set(message.id, { since: message.since, rank: message.rank ?? 0, missed: 0 });
      if (message.type === 'ping' || (message.type === 'hello' && !known)) {
        // Also a newcomer is answered, so it learns about this window at once.
        say('alive');
      }
    }
    changed();
  };
  channel?.addEventListener('message', onMessage);
  say('hello');
  const timer =
    channel === undefined
      ? undefined
      : setInterval(() => {
          for (const [other, peer] of peers) {
            if (peer.missed >= mostMissed) {
              peers.delete(other);
            }
            peer.missed += 1;
          }
          say('ping');
          changed();
        }, heartbeat);
  return {
    isLeader: leading,
    subscribe(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    update() {
      say('alive');
      changed();
    },
    leave() {
      say('bye');
    },
    dispose() {
      if (timer !== undefined) {
        clearInterval(timer);
      }
      say('bye');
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
