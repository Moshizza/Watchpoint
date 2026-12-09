import { HubConnectionBuilder } from '@microsoft/signalr';
import { MessagePackHubProtocol } from '@microsoft/signalr-protocol-msgpack';

/** The part of a SignalR `HubConnection` the client uses (so tests can replace it). */
export interface HubConnectionLike {
  start(): Promise<void>;
  stop(): Promise<void>;
  invoke<T>(method: string, ...args: unknown[]): Promise<T>;
  on(method: string, handler: (message: unknown) => void): void;
  onclose(handler: (error?: Error) => void): void;
  onreconnecting(handler: (error?: Error) => void): void;
  onreconnected(handler: () => void): void;
}

export interface ConnectionRequest {
  url: string;
  accessToken: () => Promise<string>;
  /** Delay before reconnect attempt `n` (0-based) in milliseconds. */
  retryDelay: (attempt: number) => number;
}

/** Retry delays of the reconnect policy: 0, 2, 5, 10, 30 s, then every 30 s (spec UIC §5). */
export const reconnectDelaysMs: readonly number[] = [0, 2_000, 5_000, 10_000, 30_000];

export function reconnectDelay(attempt: number): number {
  return reconnectDelaysMs[Math.min(attempt, reconnectDelaysMs.length - 1)] ?? 30_000;
}

/** Builds the real connection: MessagePack protocol, automatic reconnect, token from the auth provider. */
export function createHubConnection(request: ConnectionRequest): HubConnectionLike {
  const hub = new HubConnectionBuilder()
    .withUrl(request.url, { accessTokenFactory: request.accessToken })
    .withHubProtocol(new MessagePackHubProtocol())
    .withAutomaticReconnect({
      nextRetryDelayInMilliseconds: (context) => request.retryDelay(context.previousRetryCount),
    })
    .build();
  return {
    start: () => hub.start(),
    stop: () => hub.stop(),
    invoke: <T>(method: string, ...args: unknown[]) => hub.invoke<T>(method, ...args),
    on: (method, handler) => {
      hub.on(method, (...args: unknown[]) => {
        handler(args[0]);
      });
    },
    onclose: (handler) => {
      hub.onclose(handler);
    },
    onreconnecting: (handler) => {
      hub.onreconnecting(handler);
    },
    onreconnected: (handler) => {
      hub.onreconnected(() => {
        handler();
      });
    },
  };
}
