import { createServer, connect, type Server, type Socket } from 'node:net';
import { createApiWithAuth, type ApiClient, type AuthProvider, type ClientDescriptor } from '@watchpoint/api-client';
import { adminLogin, adminPassword } from '../../e2e/harness/index.ts';

/** An API client and its auth provider, signed in as the seed administrator through the real IDN. */
export interface SignedClient {
  readonly api: ApiClient;
  readonly auth: AuthProvider;
  readonly client: ClientDescriptor;
  /** The refresh token the platform store holds (desktop and mobile persist it; the web keeps none). */
  savedRefreshToken(): string | undefined;
}

export async function signIn(baseUrl: string, kind: ClientDescriptor['kind'] = 'desktop'): Promise<SignedClient> {
  let saved: string | undefined;
  const client: ClientDescriptor = {
    kind,
    clientInstanceId: crypto.randomUUID(),
    appVersion: 'ui-contract',
    workstationId: 'ui-contract',
  };
  const { api, auth } = createApiWithAuth({
    baseUrl,
    language: () => 'en',
    store: {
      loadRefreshToken: () => Promise.resolve(saved),
      saveRefreshToken: (token) => {
        saved = token;
        return Promise.resolve();
      },
    },
    client,
  });
  const result = await auth.signIn(adminLogin, adminPassword);
  if (result.status !== 'signed') {
    throw new Error(`sign-in answered ${result.status}`);
  }
  return { api, auth, client, savedRefreshToken: () => saved };
}

/** Polls until `probe` returns a value (not undefined), or fails with `what` after `timeoutMs`. */
export async function until<T>(probe: () => T | undefined | Promise<T | undefined>, what: string, timeoutMs = 30_000) {
  const deadline = Date.now() + timeoutMs;
  for (;;) {
    const value = await probe();
    if (value !== undefined) {
      return value;
    }
    if (Date.now() > deadline) {
      throw new Error(`timed out after ${timeoutMs} ms waiting for ${what}`);
    }
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
}

/**
 * A TCP relay in front of the node, so a test can cut the client's sockets like a network drop (not a clean close)
 * and hold new connections back until `release`.
 */
export class Relay {
  readonly url: string;
  private readonly sockets = new Set<Socket>();
  private readonly server: Server;
  private holding = false;

  private constructor(target: URL, port: number) {
    this.url = `http://127.0.0.1:${port}`;
    this.server = createServer((client) => {
      if (this.holding) {
        client.destroy();
        return;
      }
      const upstream = connect(Number(target.port), target.hostname);
      for (const socket of [client, upstream]) {
        this.sockets.add(socket);
        socket.on('close', () => this.sockets.delete(socket));
        socket.on('error', () => undefined);
      }
      client.pipe(upstream).pipe(client);
    });
  }

  static async start(target: URL, port: number): Promise<Relay> {
    const relay = new Relay(target, port);
    await new Promise<void>((resolve) => relay.server.listen(port, '127.0.0.1', resolve));
    return relay;
  }

  /** Destroys every open socket and refuses new ones until {@link release}. */
  cut(): void {
    this.holding = true;
    for (const socket of this.sockets) {
      socket.destroy();
    }
  }

  release(): void {
    this.holding = false;
  }

  async stop(): Promise<void> {
    this.cut();
    await new Promise<void>((resolve) => this.server.close(() => resolve()));
  }
}
