import { encode } from '@msgpack/msgpack';
import type { AuthProvider, SessionInfo } from '@watchpoint/api-client';
import type { HubConnectionLike } from './connection.ts';

type Handler = (message: unknown) => void;

/** A scripted hub connection: records invocations and lets the test push server messages (tests only). */
export class FakeHub implements HubConnectionLike {
  readonly invocations: { method: string; args: unknown[] }[] = [];
  starts = 0;
  stops = 0;
  nextSequence = 100;
  /** The sequence domain the fake server reports (API §8.4); change it to act as another node or a restarted one. */
  feedEpoch = 'epoch-1';
  /** Overrides the answer of an invocation. */
  answers = new Map<string, (...args: unknown[]) => unknown>();
  serverTime = () => Date.now();
  private readonly handlers = new Map<string, Handler>();
  private closeHandler: (error?: Error) => void = () => undefined;
  private reconnectingHandler: (error?: Error) => void = () => undefined;
  private reconnectedHandler: () => void = () => undefined;

  start(): Promise<void> {
    this.starts += 1;
    return Promise.resolve();
  }

  stop(): Promise<void> {
    this.stops += 1;
    return Promise.resolve();
  }

  invoke<T>(method: string, ...args: unknown[]): Promise<T> {
    this.invocations.push({ method, args });
    const answer = this.answers.get(method);
    if (answer) {
      return Promise.resolve(answer(...args) as T);
    }
    switch (method) {
      case 'Subscribe': {
        const request = args[0] as {
          ClientSubscriptionId: string;
          ResumeFrom: number | null;
          FeedEpoch?: string | null;
        };
        return Promise.resolve({
          SubscriptionId: request.ClientSubscriptionId,
          Resumed: request.ResumeFrom !== null && request.FeedEpoch === this.feedEpoch,
          Sequence: this.nextSequence,
          Error: null,
          FeedEpoch: this.feedEpoch,
        } as T);
      }
      case 'Ping':
        return Promise.resolve(this.serverTime() as T);
      default:
        return Promise.resolve(undefined as T);
    }
  }

  on(method: string, handler: Handler): void {
    this.handlers.set(method, handler);
  }

  onclose(handler: (error?: Error) => void): void {
    this.closeHandler = handler;
  }

  onreconnecting(handler: (error?: Error) => void): void {
    this.reconnectingHandler = handler;
  }

  onreconnected(handler: () => void): void {
    this.reconnectedHandler = handler;
  }

  // --- server side ---

  push(method: string, message: unknown): void {
    this.handlers.get(method)?.(message);
  }

  snapshot(subscriptionId: string, sequence: number, items: unknown[][], chunk = 0, chunkCount = 1): void {
    this.push('Snapshot', {
      SubscriptionId: subscriptionId,
      Sequence: sequence,
      Chunk: chunk,
      ChunkCount: chunkCount,
      ItemsMsgPack: encode(items),
    });
  }

  delta(subscriptionId: string, sequence: number, items: unknown[][]): void {
    this.push('Delta', { SubscriptionId: subscriptionId, Sequence: sequence, ItemsMsgPack: encode(items) });
  }

  dropAndReconnect(): void {
    this.reconnectingHandler();
    this.reconnectedHandler();
  }

  close(error?: Error): void {
    this.closeHandler(error);
  }

  calls(method: string): unknown[][] {
    return this.invocations.filter((i) => i.method === method).map((i) => i.args);
  }

  factory = (): HubConnectionLike => this;
}

/** An {@link AuthProvider} with a controllable session lifetime (tests only). */
export function stubAuth(session?: Partial<SessionInfo>): AuthProvider & { refreshes: number; token: string } {
  const auth = {
    refreshes: 0,
    token: 'token-1',
    session: {
      sessionId: 's',
      user: undefined,
      clientKind: 'desktop',
      restored: false,
      accessExpiresAt: Date.now() + 600_000,
      ...session,
    } as SessionInfo,
    getAccessToken: (): Promise<string | undefined> => Promise.resolve(auth.token),
    refresh: () => {
      auth.refreshes += 1;
      auth.token = `token-${auth.refreshes + 1}`;
      auth.session = { ...auth.session, accessExpiresAt: Date.now() + 600_000 };
      return Promise.resolve(true);
    },
    resume: () => Promise.resolve(true),
    signIn: () => Promise.reject(new Error('not used')),
    verifyMfa: () => Promise.reject(new Error('not used')),
    beginMfaEnrolment: () => Promise.reject(new Error('not used')),
    completeMfaEnrolment: () => Promise.reject(new Error('not used')),
    changePassword: () => Promise.reject(new Error('not used')),
    unlock: () => Promise.reject(new Error('not used')),
    exchangeExternal: () => Promise.reject(new Error('not used')),
    signOut: () => Promise.resolve(),
    subscribe: () => () => undefined,
  };
  return auth as AuthProvider & { refreshes: number; token: string };
}
