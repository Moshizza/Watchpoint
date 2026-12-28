import { ApiError, type AuthProvider } from '@watchpoint/api-client';
import { createHubConnection, reconnectDelay, type ConnectionRequest, type HubConnectionLike } from './connection.ts';
import { decodeItems } from './decode.ts';

export type LiveStatus = 'connecting' | 'connected' | 'reconnecting' | 'disconnected';

export interface LiveClientOptions {
  /** `${baseUrl}/hub/v1?v=1`. */
  url: string;
  auth: AuthProvider;
  onStatus?: (status: LiveStatus) => void;
  /** The server ended the stream for good (`sessionRevoked`, `signedInElsewhere`, `networkNotAllowed`, `maintenance`): sign out or show the maintenance screen. */
  onClosing?: (reason: string) => void;
  /** The connection is too slow: the node dropped updates and sends a fresh snapshot (API §8.6). */
  onSlow?: () => void;
  /** Connection factory (tests); defaults to the SignalR connection with the MessagePack protocol. */
  createConnection?: (request: ConnectionRequest) => HubConnectionLike;
  /** Clock in epoch milliseconds (tests); defaults to `Date.now`. */
  now?: () => number;
}

export interface SubscriptionHandlers<TItem, TDelta> {
  /** One call per chunk; `complete` is true on the last one. The first chunk replaces whatever the subscriber held. */
  onSnapshot(items: TItem[], sequence: number, complete: boolean): void;
  onDelta(delta: TDelta, sequence: number): void;
  /** The server lost the thread: clear local state and wait for the new snapshot. */
  onResync(reason: string): void;
  onError?(error: ApiError): void;
  /** Decodes the positional items of this topic; the raw arrays are passed through when absent. */
  decodeSnapshotItem?(raw: readonly unknown[]): TItem;
  decodeDeltaItem?(raw: readonly unknown[]): TDelta;
}

export interface LiveSubscription {
  update(filter: unknown): Promise<void>;
  close(): Promise<void>;
  readonly lastSequence: number;
}

export interface LiveClient {
  /**
   * Connects for the session of the auth provider. There is one connection for a session: called again for the same one (each
   * token refresh of the desktop does), it gives the new token to that connection. Another session replaces and closes it.
   */
  start(): Promise<void>;
  stop(): Promise<void>;
  subscribe<TItem, TDelta>(
    topic: string,
    filter: unknown,
    handlers: SubscriptionHandlers<TItem, TDelta>,
  ): LiveSubscription;
  readonly status: LiveStatus;
  /** Server clock minus client clock in milliseconds (from `Ping`). */
  readonly serverTimeOffsetMs: number;
  /**
   * Diagnostics: how often a subscription was opened again because the server sent its deltas out of order (API §8.4).
   * Zero unless the server has a fault.
   */
  readonly outOfOrderResyncs: number;
  /**
   * Calls `listener` once after the server says the user's rights changed, however many open lists it says it for
   * (API §8.6), so that what was read over REST is read again. Returns the way to stop.
   */
  onRightsChanged?(listener: () => void): () => void;
  /**
   * Ends the subscriptions of these topics on the server until `resume`, also those opened in the meantime (WEB §6: a hidden
   * tab). Their subscribers get `onResync('paused')`, so that nothing old is shown as current, and a fresh snapshot afterwards.
   */
  pause(topics: readonly string[]): void;
  resume(): void;
}

interface WireError {
  Code?: string;
  Args?: Record<string, string>;
  Fields?: { Path?: string; Code?: string; Args?: Record<string, string> }[];
}

interface SubscribeResult {
  SubscriptionId: string;
  Resumed: boolean;
  Sequence: number;
  Error?: WireError | null;
  /** The sequence domain of the serving process (API §8.4); sent back with ResumeFrom. */
  FeedEpoch?: string;
}

interface SnapshotWire {
  SubscriptionId: string;
  Sequence: number;
  Chunk: number;
  ChunkCount: number;
  ItemsMsgPack: Uint8Array;
}

interface DeltaWire {
  SubscriptionId: string;
  Sequence: number;
  ItemsMsgPack: Uint8Array;
}

interface ResyncWire {
  SubscriptionId: string;
  Reason: string;
}

interface ClosingWire {
  Reason: string;
}

interface Entry {
  id: string;
  topic: string;
  filter: unknown;
  // The handlers are typed per call to subscribe; the entry only passes decoded values through.
  handlers: SubscriptionHandlers<unknown, unknown>;
  lastSequence: number;
  /** The epoch `lastSequence` belongs to: a resume on another node or a restarted one gets a snapshot (API §8.4). */
  feedEpoch: string | null;
  /** Chunks of the snapshot being received, by index; applied in order. */
  pending: Map<number, SnapshotWire>;
  nextChunk: number;
  /**
   * A Subscribe asking to resume is in flight. The server sends a fresh snapshot before it answers `Resumed: false`, so
   * a snapshot arriving now is that answer: the old state is dropped before the snapshot, not after it.
   */
  resuming: boolean;
  /** `lastSequence` comes from a delta: another one at or below it was overtaken on its way (API §8.4). */
  positionFromDelta: boolean;
  /** A delta was lost: the next Subscribe asks for a snapshot, as a resume from `lastSequence` would skip it again. */
  needsSnapshot: boolean;
  /** The resubscribe for a lost delta is running. */
  healing: boolean;
  /** The resubscribe for a lost delta is waiting for its back-off. */
  healTimer: ReturnType<typeof setTimeout> | undefined;
  /** Resubscribes for lost deltas since the last quiet period, and when the last one was made. */
  healAttempts: number;
  lastHealAt: number;
  subscribed: boolean;
  closed: boolean;
  /** The topic is paused: nothing is asked and nothing that still arrives counts. */
  paused: boolean;
}

const renewalFraction = 0.8;
/** A subscription without a lost delta for this long starts its back-off again. */
const healQuietMs = 60_000;
/** The `Resync` reason, and the code of a refused `Subscribe`, when the right to view a topic is lost (API §8.6). */
export const accessEndedReason = 'common.forbidden';
/** The server sends one `Resync` per open list; they arrive together. */
const rightsCoalesceMs = 250;
const fatalClosings: ReadonlySet<string> = new Set([
  'sessionRevoked',
  'signedInElsewhere',
  'networkNotAllowed',
  'maintenance',
]);

function toApiError(error: WireError): ApiError {
  return new ApiError({
    status: 400,
    code: error.Code ?? 'api.live.error',
    args: error.Args ?? {},
    fieldErrors: (error.Fields ?? []).map((f) => ({ path: f.Path ?? '', code: f.Code ?? '', args: f.Args ?? {} })),
  });
}

export function createLiveClient(options: LiveClientOptions): LiveClient {
  const now = options.now ?? (() => Date.now());
  const entries = new Map<string, Entry>();
  let status: LiveStatus = 'disconnected';
  let offset = 0;
  let counter = 0;
  let connection: HubConnectionLike | undefined;
  /** The session `connection` was made for, and its first connect. */
  let connectedSession: string | undefined;
  let starting: Promise<void> = Promise.resolve();
  /** The access token the server has for `connection`; `undefined` until it asked for one. */
  let givenToken: string | undefined;
  let stopped = true;
  let fatal = false;
  let closingReason: string | undefined;
  let renewal: ReturnType<typeof setTimeout> | undefined;
  /** The connection a reconnect loop runs for. */
  let reconnecting: HubConnectionLike | undefined;
  let outOfOrderResyncs = 0;
  let pausedTopics: ReadonlySet<string> = new Set();
  const rightsListeners = new Set<() => void>();
  let rightsTimer: ReturnType<typeof setTimeout> | undefined;

  const rightsChanged = () => {
    rightsTimer ??= setTimeout(() => {
      rightsTimer = undefined;
      rightsListeners.forEach((listener) => listener());
    }, rightsCoalesceMs);
  };

  const setStatus = (next: LiveStatus) => {
    if (status !== next) {
      status = next;
      options.onStatus?.(next);
    }
  };

  const invoke = <T>(method: string, ...args: unknown[]): Promise<T> => {
    if (connection === undefined) {
      return Promise.reject(new Error('live connection is not started'));
    }
    return connection.invoke<T>(method, ...args);
  };

  const request = (entry: Entry, resumeFrom: number | null) => ({
    Topic: entry.topic,
    Filter: JSON.stringify(entry.filter),
    ResumeFrom: resumeFrom,
    ClientSubscriptionId: entry.id,
    FeedEpoch: resumeFrom === null ? null : entry.feedEpoch,
  });

  const notResumed = (entry: Entry) => {
    entry.resuming = false;
    entry.lastSequence = 0;
    entry.pending.clear();
    entry.nextChunk = 0;
    entry.handlers.onResync('notResumed');
  };

  const subscribeEntry = async (entry: Entry, resume: boolean): Promise<void> => {
    if (entry.paused) {
      return;
    }
    const resumeFrom = resume && !entry.needsSnapshot && entry.lastSequence > 0 ? entry.lastSequence : null;
    entry.resuming = resumeFrom !== null;
    if (resumeFrom === null) {
      // This request brings the snapshot a waiting resubscribe would ask for.
      clearTimeout(entry.healTimer);
      entry.healTimer = undefined;
    }
    try {
      const result = await invoke<SubscribeResult>('Subscribe', request(entry, resumeFrom));
      const resuming = entry.resuming;
      entry.resuming = false;
      if (entry.paused) {
        return; // Paused since: the server was told already.
      }
      if (result.Error) {
        entry.subscribed = false;
        entry.handlers.onError?.(toApiError(result.Error));
        return;
      }
      entry.subscribed = true;
      if (resumeFrom === null && entry.healTimer === undefined) {
        entry.needsSnapshot = false;
      }
      entry.feedEpoch = result.FeedEpoch ?? null;
      if (resuming && !result.Resumed) {
        // The server could not replay what was missed: it sends a fresh snapshot, so start from scratch. (Unless that
        // snapshot already arrived: then the Snapshot handler did this, and clearing now would drop it.)
        notResumed(entry);
      }
    } catch (cause) {
      entry.subscribed = false;
      entry.resuming = false;
      if (!stopped && !entry.paused) {
        entry.handlers.onError?.(
          cause instanceof ApiError ? cause : new ApiError({ status: 0, code: 'api.live.subscribe_failed' }),
        );
      }
    }
  };

  /**
   * The server sent a delta after a later one: what it says is lost, and values it changed would look current (API §8.4).
   * Subscribes again for a fresh snapshot; what is shown stays until the snapshot replaces it. One request at a time per
   * subscription, with a back-off, so a server that keeps breaking the order is not flooded.
   */
  const heal = (entry: Entry, sequence: number) => {
    if (entry.healing || entry.healTimer !== undefined) {
      return;
    }
    entry.needsSnapshot = true;
    if (entry.healAttempts > 0 && now() - entry.lastHealAt >= healQuietMs) {
      entry.healAttempts = 0;
    }
    const wait = Math.max(0, entry.lastHealAt + reconnectDelay(entry.healAttempts) - now());
    entry.healTimer = setTimeout(
      () => {
        entry.healTimer = undefined;
        // Offline: the reconnect subscribes again, and `needsSnapshot` makes it ask for a snapshot.
        if (entry.closed || !entry.needsSnapshot || status !== 'connected') {
          return;
        }
        entry.healAttempts += 1;
        entry.lastHealAt = now();
        outOfOrderResyncs += 1;
        console.warn(`live: '${entry.topic}' delta ${sequence} arrived out of order, asking for a fresh snapshot`);
        entry.healing = true;
        void subscribeEntry(entry, false).finally(() => {
          entry.healing = false;
          if (entry.needsSnapshot && !entry.closed && status === 'connected') {
            heal(entry, sequence); // The request failed: again after the back-off.
          }
        });
      },
      entry.healAttempts === 0 ? 0 : wait,
    );
  };

  const measureOffset = async () => {
    const before = now();
    const server = await invoke<number>('Ping', before);
    const after = now();
    offset = Number(server) - (before + after) / 2;
  };

  /** False once `hub` was stopped or replaced: nothing it still says counts. */
  const isCurrent = (hub: HubConnectionLike) => connection === hub && !stopped && !fatal;

  /** Gives the server the current access token, when it has an older one. */
  const giveToken = async () => {
    const hub = connection;
    const token = await options.auth.getAccessToken();
    if (token === undefined || token === givenToken || connection !== hub || status !== 'connected') {
      return;
    }
    givenToken = token;
    // A failure surfaces as the server's Closing(tokenExpired); the reconnect path refreshes again.
    await invoke('RenewToken', token);
  };

  /** `failures`: refreshes in a row that did not work; the next one waits longer each time. */
  const scheduleRenewal = (failures = 0) => {
    clearTimeout(renewal);
    const expires = options.auth.session?.accessExpiresAt;
    if (stopped || expires === undefined) {
      return;
    }
    const delay = failures > 0 ? reconnectDelay(failures) : Math.max(0, (expires - now()) * renewalFraction);
    renewal = setTimeout(() => {
      void (async () => {
        let renewed = false;
        try {
          renewed = await options.auth.refresh();
          if (renewed) {
            await giveToken();
          }
        } catch {
          // See giveToken.
        }
        scheduleRenewal(renewed ? 0 : failures + 1);
      })();
    }, delay);
  };

  const onConnected = async (hub: HubConnectionLike, resume: boolean) => {
    if (!isCurrent(hub)) {
      // The session ended, or another one began, while this connection was being made.
      await hub.stop();
      return;
    }
    setStatus('connected');
    if (givenToken !== undefined) {
      void giveToken().catch(() => undefined); // Refreshed while connecting.
    }
    await measureOffset().catch(() => undefined);
    scheduleRenewal();
    await Promise.all([...entries.values()].filter((e) => !e.closed).map((e) => subscribeEntry(e, resume)));
  };

  const deliverSnapshot = (entry: Entry) => {
    for (
      let chunk = entry.pending.get(entry.nextChunk);
      chunk !== undefined;
      chunk = entry.pending.get(entry.nextChunk)
    ) {
      entry.pending.delete(entry.nextChunk);
      entry.nextChunk += 1;
      const complete = chunk.Chunk === chunk.ChunkCount - 1;
      const decode = entry.handlers.decodeSnapshotItem ?? ((raw: readonly unknown[]) => raw);
      entry.lastSequence = Math.max(entry.lastSequence, chunk.Sequence);
      entry.handlers.onSnapshot(decodeItems(chunk.ItemsMsgPack).map(decode), chunk.Sequence, complete);
      if (complete) {
        entry.nextChunk = 0;
      }
    }
  };

  const wire = (hub: HubConnectionLike) => {
    const on = (method: string, handler: (message: unknown) => void) => {
      hub.on(method, (message) => {
        if (connection === hub) {
          handler(message);
        }
      });
    };
    on('Snapshot', (message) => {
      const wireMessage = message as SnapshotWire;
      const entry = entries.get(wireMessage.SubscriptionId);
      if (entry === undefined || entry.closed || entry.paused) {
        return;
      }
      if (wireMessage.Chunk === 0) {
        if (entry.resuming) {
          // A snapshot while resuming: the server did not resume (its answer follows).
          notResumed(entry);
        }
        // A new snapshot supersedes anything half received.
        entry.pending.clear();
        entry.nextChunk = 0;
        entry.lastSequence = 0;
        entry.positionFromDelta = false;
        if (entry.healing) {
          // The snapshot goes out before the answer to Subscribe: a delta lost from here on is a new fault.
          entry.healing = false;
          entry.needsSnapshot = false;
        }
      }
      entry.pending.set(wireMessage.Chunk, wireMessage);
      deliverSnapshot(entry);
    });
    on('Delta', (message) => {
      const wireMessage = message as DeltaWire;
      const entry = entries.get(wireMessage.SubscriptionId);
      if (entry === undefined || entry.closed || entry.paused) {
        return;
      }
      if (wireMessage.Sequence <= entry.lastSequence) {
        // At or below a snapshot: it holds the change already. At or below a delta: the order was broken.
        if (entry.positionFromDelta) {
          heal(entry, wireMessage.Sequence);
        }
        return;
      }
      entry.lastSequence = wireMessage.Sequence;
      entry.positionFromDelta = true;
      const decode = entry.handlers.decodeDeltaItem ?? ((raw: readonly unknown[]) => raw);
      for (const item of decodeItems(wireMessage.ItemsMsgPack)) {
        entry.handlers.onDelta(decode(item), wireMessage.Sequence);
      }
    });
    on('Resync', (message) => {
      const wireMessage = message as ResyncWire;
      if (wireMessage.Reason === 'rightsChanged' || wireMessage.Reason === accessEndedReason) {
        rightsChanged();
      }
      const entry = entries.get(wireMessage.SubscriptionId);
      if (entry === undefined || entry.closed || entry.paused) {
        return;
      }
      if (wireMessage.Reason === 'overflow') {
        options.onSlow?.();
      }
      entry.lastSequence = 0;
      entry.pending.clear();
      entry.nextChunk = 0;
      entry.handlers.onResync(wireMessage.Reason);
      if (wireMessage.Reason === accessEndedReason) {
        // The server ended the subscription (API §8.6): nothing follows, and it is not asked for again by itself.
        entry.subscribed = false;
        entry.needsSnapshot = false;
        clearTimeout(entry.healTimer);
        entry.healTimer = undefined;
        entry.handlers.onError?.(toApiError({ Code: accessEndedReason }));
      }
    });
    on('Notice', () => undefined);
    on('Closing', (message) => {
      closingReason = (message as ClosingWire).Reason;
      if (fatalClosings.has(closingReason)) {
        fatal = true;
        stopped = true;
        clearTimeout(renewal);
        setStatus('disconnected');
        void hub.stop();
        options.onClosing?.(closingReason);
      }
    });
    hub.onreconnecting(() => {
      if (isCurrent(hub)) {
        setStatus('reconnecting');
      }
    });
    hub.onreconnected(() => {
      void onConnected(hub, true);
    });
    hub.onclose(() => {
      if (connection !== hub) {
        return;
      }
      clearTimeout(renewal);
      if (stopped || fatal) {
        setStatus('disconnected');
        return;
      }
      void reconnect(hub);
    });
  };

  // Used when the server ends the connection cleanly (`overloaded`, `shutdown`, `tokenExpired`): the SignalR client
  // does not retry those itself.
  const reconnect = async (hub: HubConnectionLike) => {
    if (reconnecting === hub) {
      return;
    }
    reconnecting = hub;
    setStatus('reconnecting');
    try {
      if (closingReason === 'tokenExpired') {
        await options.auth.refresh();
      }
      closingReason = undefined;
      for (let attempt = 0; isCurrent(hub); attempt++) {
        await new Promise<void>((resolve) => setTimeout(resolve, reconnectDelay(attempt)));
        if (!isCurrent(hub)) {
          break;
        }
        try {
          await hub.start();
          reconnecting = undefined;
          await onConnected(hub, true);
          return;
        } catch {
          // Try again after the next delay.
        }
      }
    } finally {
      if (reconnecting === hub) {
        reconnecting = undefined;
      }
    }
  };

  return {
    async start() {
      const session = options.auth.session?.sessionId;
      const before = connection;
      if (before !== undefined && isCurrent(before) && session === connectedSession) {
        if (status === 'connected') {
          scheduleRenewal();
          await giveToken().catch(() => undefined);
        }
        return starting;
      }
      const replaced = stopped || fatal ? undefined : before;
      stopped = false;
      fatal = false;
      closingReason = undefined;
      givenToken = undefined;
      clearTimeout(renewal);
      setStatus('connecting');
      const factory = options.createConnection ?? createHubConnection;
      const hub: HubConnectionLike = factory({
        url: options.url,
        accessToken: async () => {
          const token = (await options.auth.getAccessToken()) ?? '';
          // Not while connected: there the server only takes a new token from RenewToken.
          if (connection === hub && status !== 'connected') {
            givenToken = token;
          }
          return token;
        },
        retryDelay: reconnectDelay,
      });
      connection = hub;
      connectedSession = session;
      wire(hub);
      starting = (async () => {
        void replaced?.stop().catch(() => undefined);
        try {
          await hub.start();
        } catch (error) {
          if (connection === hub) {
            connection = undefined; // The next start makes a new one.
          }
          throw error;
        }
        await onConnected(hub, false);
      })();
      return starting;
    },
    async stop() {
      stopped = true;
      clearTimeout(renewal);
      clearTimeout(rightsTimer);
      rightsTimer = undefined;
      setStatus('disconnected');
      await connection?.stop();
    },
    subscribe<TItem, TDelta>(topic: string, filter: unknown, handlers: SubscriptionHandlers<TItem, TDelta>) {
      counter += 1;
      const entry: Entry = {
        id: `s${counter}`,
        topic,
        filter,
        handlers: handlers as SubscriptionHandlers<unknown, unknown>,
        lastSequence: 0,
        feedEpoch: null,
        pending: new Map(),
        nextChunk: 0,
        resuming: false,
        positionFromDelta: false,
        needsSnapshot: false,
        healing: false,
        healTimer: undefined,
        healAttempts: 0,
        lastHealAt: 0,
        subscribed: false,
        closed: false,
        paused: pausedTopics.has(topic),
      };
      entries.set(entry.id, entry);
      if (status === 'connected') {
        void subscribeEntry(entry, false);
      }
      return {
        get lastSequence() {
          return entry.lastSequence;
        },
        async update(next: unknown) {
          entry.filter = next;
          if (status === 'connected' && entry.subscribed) {
            const result = await invoke<SubscribeResult>('UpdateSubscription', entry.id, request(entry, null));
            if (result.Error) {
              entry.handlers.onError?.(toApiError(result.Error));
            }
          } else if (status === 'connected') {
            await subscribeEntry(entry, false);
          }
        },
        async close() {
          entry.closed = true;
          clearTimeout(entry.healTimer);
          entries.delete(entry.id);
          if (status === 'connected' && entry.subscribed) {
            await invoke('Unsubscribe', entry.id).catch(() => undefined);
          }
        },
      };
    },
    get status() {
      return status;
    },
    get serverTimeOffsetMs() {
      return offset;
    },
    get outOfOrderResyncs() {
      return outOfOrderResyncs;
    },
    pause(topics: readonly string[]) {
      pausedTopics = new Set(topics);
      for (const entry of entries.values()) {
        if (entry.paused || !pausedTopics.has(entry.topic)) {
          continue;
        }
        entry.paused = true;
        entry.subscribed = false;
        entry.resuming = false;
        entry.lastSequence = 0;
        entry.positionFromDelta = false;
        entry.needsSnapshot = false;
        entry.pending.clear();
        entry.nextChunk = 0;
        clearTimeout(entry.healTimer);
        entry.healTimer = undefined;
        if (status === 'connected') {
          // Also when its Subscribe has no answer yet: the server takes the calls of a connection in their order.
          void invoke('Unsubscribe', entry.id).catch(() => undefined);
        }
        entry.handlers.onResync('paused');
      }
    },
    resume() {
      pausedTopics = new Set();
      for (const entry of entries.values()) {
        if (entry.paused) {
          entry.paused = false;
          if (status === 'connected') {
            void subscribeEntry(entry, false);
          }
        }
      }
    },
    onRightsChanged(listener: () => void) {
      rightsListeners.add(listener);
      return () => void rightsListeners.delete(listener);
    },
  };
}
