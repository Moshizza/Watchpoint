import { ApiError, type AuthProvider } from '@watchpoint/api-client';
import { createHubConnection, reconnectDelay, type ConnectionRequest, type HubConnectionLike } from './connection.ts';
import { decodeItems } from './decode.ts';

export type LiveStatus = 'connecting' | 'connected' | 'reconnecting' | 'disconnected';

export interface LiveClientOptions {
  /** `${baseUrl}/hub/v1?v=1`. */
  url: string;
  auth: AuthProvider;
  onStatus?: (status: LiveStatus) => void;
  /** The server ended the stream for good (`sessionRevoked`, `maintenance`): sign out or show the maintenance screen. */
  onClosing?: (reason: string) => void;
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
  subscribed: boolean;
  closed: boolean;
}

const renewalFraction = 0.8;
const fatalClosings: ReadonlySet<string> = new Set(['sessionRevoked', 'maintenance']);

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
  let stopped = true;
  let fatal = false;
  let closingReason: string | undefined;
  let renewal: ReturnType<typeof setTimeout> | undefined;
  let reconnecting = false;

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
    const resumeFrom = resume && entry.lastSequence > 0 ? entry.lastSequence : null;
    entry.resuming = resumeFrom !== null;
    try {
      const result = await invoke<SubscribeResult>('Subscribe', request(entry, resumeFrom));
      const resuming = entry.resuming;
      entry.resuming = false;
      if (result.Error) {
        entry.subscribed = false;
        entry.handlers.onError?.(toApiError(result.Error));
        return;
      }
      entry.subscribed = true;
      entry.feedEpoch = result.FeedEpoch ?? null;
      if (resuming && !result.Resumed) {
        // The server could not replay what was missed: it sends a fresh snapshot, so start from scratch. (Unless that
        // snapshot already arrived: then the Snapshot handler did this, and clearing now would drop it.)
        notResumed(entry);
      }
    } catch (cause) {
      entry.subscribed = false;
      entry.resuming = false;
      if (!stopped) {
        entry.handlers.onError?.(
          cause instanceof ApiError ? cause : new ApiError({ status: 0, code: 'api.live.subscribe_failed' }),
        );
      }
    }
  };

  const measureOffset = async () => {
    const before = now();
    const server = await invoke<number>('Ping', before);
    const after = now();
    offset = Number(server) - (before + after) / 2;
  };

  const scheduleRenewal = () => {
    clearTimeout(renewal);
    const expires = options.auth.session?.accessExpiresAt;
    if (stopped || expires === undefined) {
      return;
    }
    const delay = Math.max(0, (expires - now()) * renewalFraction);
    renewal = setTimeout(() => {
      void (async () => {
        try {
          if (await options.auth.refresh()) {
            const token = await options.auth.getAccessToken();
            if (token !== undefined) {
              await invoke('RenewToken', token);
            }
          }
        } catch {
          // A failed renewal surfaces as the server's Closing(tokenExpired); the reconnect path refreshes again.
        }
        scheduleRenewal();
      })();
    }, delay);
  };

  const onConnected = async (resume: boolean) => {
    setStatus('connected');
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
    hub.on('Snapshot', (message) => {
      const wireMessage = message as SnapshotWire;
      const entry = entries.get(wireMessage.SubscriptionId);
      if (entry === undefined || entry.closed) {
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
      }
      entry.pending.set(wireMessage.Chunk, wireMessage);
      deliverSnapshot(entry);
    });
    hub.on('Delta', (message) => {
      const wireMessage = message as DeltaWire;
      const entry = entries.get(wireMessage.SubscriptionId);
      if (entry === undefined || entry.closed || wireMessage.Sequence <= entry.lastSequence) {
        return;
      }
      entry.lastSequence = wireMessage.Sequence;
      const decode = entry.handlers.decodeDeltaItem ?? ((raw: readonly unknown[]) => raw);
      for (const item of decodeItems(wireMessage.ItemsMsgPack)) {
        entry.handlers.onDelta(decode(item), wireMessage.Sequence);
      }
    });
    hub.on('Resync', (message) => {
      const wireMessage = message as ResyncWire;
      const entry = entries.get(wireMessage.SubscriptionId);
      if (entry === undefined || entry.closed) {
        return;
      }
      entry.lastSequence = 0;
      entry.pending.clear();
      entry.nextChunk = 0;
      entry.handlers.onResync(wireMessage.Reason);
    });
    hub.on('Notice', () => undefined);
    hub.on('Closing', (message) => {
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
      setStatus('reconnecting');
    });
    hub.onreconnected(() => {
      void onConnected(true);
    });
    hub.onclose(() => {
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
    if (reconnecting) {
      return;
    }
    reconnecting = true;
    setStatus('reconnecting');
    try {
      if (closingReason === 'tokenExpired') {
        await options.auth.refresh();
      }
      closingReason = undefined;
      for (let attempt = 0; !stopped && !fatal; attempt++) {
        await new Promise<void>((resolve) => setTimeout(resolve, reconnectDelay(attempt)));
        if (stopped || fatal) {
          break;
        }
        try {
          await hub.start();
          reconnecting = false;
          await onConnected(true);
          return;
        } catch {
          // Try again after the next delay.
        }
      }
    } finally {
      reconnecting = false;
    }
  };

  return {
    async start() {
      stopped = false;
      fatal = false;
      setStatus('connecting');
      const factory = options.createConnection ?? createHubConnection;
      connection = factory({
        url: options.url,
        accessToken: async () => (await options.auth.getAccessToken()) ?? '',
        retryDelay: reconnectDelay,
      });
      wire(connection);
      await connection.start();
      await onConnected(false);
    },
    async stop() {
      stopped = true;
      clearTimeout(renewal);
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
        subscribed: false,
        closed: false,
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
  };
}
