import { createServer, connect, type Server, type Socket } from 'node:net';
import { chromium, expect, type Browser, type Page } from '@playwright/test';
import { createApiWithAuth, type ApiClient, type AuthProvider, type ClientDescriptor } from '@watchpoint/api-client';
import { adminLogin, adminPassword } from '../../e2e/harness/index.ts';

/** An API client and its auth provider, signed in as the seed administrator through the real IDN. */
export interface SignedClient {
  readonly api: ApiClient;
  readonly auth: AuthProvider;
  readonly client: ClientDescriptor;
  /** The refresh token the platform store holds (desktop and mobile persist it; the web keeps none). */
  savedRefreshToken(): string | undefined;
  /** The names of the cookies a browser would hold (web). */
  cookies(): string[];
}

export async function signIn(baseUrl: string, kind: ClientDescriptor['kind'] = 'desktop'): Promise<SignedClient> {
  let saved: string | undefined;
  const client: ClientDescriptor = {
    kind,
    clientInstanceId: crypto.randomUUID(),
    appVersion: 'ui-contract',
    workstationId: 'ui-contract',
  };
  // The web client's refresh token is a cookie: this process keeps it, as a browser does (spec WEB §4).
  const jar = new Map<string, string>();
  const withCookies = async (request: Request): Promise<Response> => {
    if (jar.size > 0) {
      request.headers.set('Cookie', [...jar].map(([name, value]) => `${name}=${value}`).join('; '));
    }
    const response = await fetch(request);
    for (const cookie of response.headers.getSetCookie()) {
      const [name = '', value = ''] = (cookie.split(';')[0] ?? '').split('=');
      if (value === '') {
        jar.delete(name);
      } else {
        jar.set(name, value);
      }
    }
    return response;
  };
  const { api, auth } = createApiWithAuth({
    baseUrl,
    ...(kind === 'web' ? { fetch: withCookies } : {}),
    language: () => 'en',
    store: {
      csrfToken: () => jar.get('__Host-wp_csrf'),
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
  return { api, auth, client, savedRefreshToken: () => saved, cookies: () => [...jar.keys()] };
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

/** A Chromium of the runner (CI: the preinstalled Chrome), or the one `UI_CONTRACT_CHROMIUM` names. */
export function launchChromium(): Promise<Browser> {
  const executablePath = process.env['UI_CONTRACT_CHROMIUM'];
  return chromium.launch(executablePath ? { executablePath } : process.env['CI'] ? { channel: 'chrome' } : {});
}

/**
 * The shell's preload bridge (apps/desktop/src/shared/bridge.ts) as a browser page has it in a test: no vault, one
 * main window, never the sound leader, no workstation certificate. Everything else the page does goes to the node.
 */
function shellBridge() {
  const none = () => Promise.resolve();
  (globalThis as Record<string, unknown>)['watchpointDesktop'] = {
    getInfo: () =>
      Promise.resolve({
        shellVersion: 'ui-contract',
        platform: 'linux',
        profileId: 'ui-contract',
        clientInstanceId: '6f0e6c3a-0d7c-4d3e-9c55-2b1f4a9e7d10',
        tokensPersistent: false,
      }),
    tokens: { load: () => Promise.resolve(undefined), save: none },
    failover: none,
    openExternal: none,
    windows: { open: none, restore: none, bringToFront: none, kind: () => 'main' },
    notify: none,
    sound: { isLeader: () => Promise.resolve(false), onLeaderChange: () => () => undefined },
    onNavigate: () => () => undefined,
    workstation: {
      status: () => Promise.resolve({ state: 'notEnrolled' }),
      enroll: () => Promise.resolve({ state: 'unavailable', error: 'unavailable' }),
      signIn: () => Promise.resolve({ status: 503 }),
    },
  };
}

/** The desktop UI bundle as the node serves it, headers included, with the seed administrator signed in. */
export async function openDesktopUi(browser: Browser, baseUrl: string): Promise<Page> {
  const page = await browser.newPage();
  await page.addInitScript(shellBridge);
  await page.goto(`${baseUrl}/app/desktop/`);
  const heading = page.getByRole('heading', { name: 'Sign in' });
  await expect(heading).toBeVisible({ timeout: 30_000 });
  await page.getByLabel('Login').fill(adminLogin);
  await page.getByLabel('Password', { exact: true }).fill(adminPassword);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(heading).toBeHidden({ timeout: 15_000 });
  return page;
}
