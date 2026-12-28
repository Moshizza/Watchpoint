import { createWebAudioSounds, type OperationPlatform } from '@watchpoint/operation';

/** Where the node serves the app; the router's base. */
export const basename = '/app/web';

/** What the platform needs of the browser's window (a part of it in tests). */
export interface BrowserWindow {
  readonly location: Pick<Location, 'origin' | 'assign'>;
  readonly document: Pick<Document, 'cookie'>;
  readonly localStorage: Pick<Storage, 'getItem' | 'setItem'>;
  readonly sessionStorage: Pick<Storage, 'getItem' | 'setItem'>;
  readonly navigator: { readonly locks?: Pick<LockManager, 'request'> | undefined };
}

const instanceKey = 'wp.clientInstanceId';
const fromKey = 'wp.signIn.from';
const refreshLock = 'wp.refresh';
/** A tab that does not give the lock back for this long is not waited for: the node sorts out two at once (IDN §6.3). */
export const lockWaitMs = 5000;

/**
 * The id of this browser, the same in all its tabs, because they share one session cookie, which belongs to it. Read
 * each time: of two tabs that make the first one at the same moment, both go on with the one that stayed.
 */
export function clientInstanceId(storage: BrowserWindow['localStorage']): string {
  const known = storage.getItem(instanceKey);
  if (known !== null && known !== '') {
    return known;
  }
  storage.setItem(instanceKey, crypto.randomUUID());
  return storage.getItem(instanceKey) ?? '';
}

function cookieOf(document: Pick<Document, 'cookie'>, name: string): string | undefined {
  const start = `${name}=`;
  const found = document.cookie.split('; ').find((cookie) => cookie.startsWith(start));
  return found === undefined || found === start ? undefined : found.slice(start.length);
}

/**
 * Runs `run` while no other tab of this browser does. The browser gives the lock back when a tab is closed or dies. Without
 * the Web Locks API, or when a tab holds the lock too long, it runs all the same.
 */
export async function whileNoOtherTab<T>(
  locks: Pick<LockManager, 'request'> | undefined,
  run: () => Promise<T>,
): Promise<T> {
  if (locks === undefined) {
    return run();
  }
  let started = false;
  const waiting = new AbortController();
  const timer = setTimeout(() => {
    waiting.abort();
  }, lockWaitMs);
  try {
    return (await locks.request(refreshLock, { signal: waiting.signal }, () => {
      started = true;
      clearTimeout(timer);
      return run();
    })) as T;
  } catch (error) {
    if (started) {
      throw error;
    }
    return await run();
  } finally {
    clearTimeout(timer);
  }
}

/** The operation UI's platform adapter in a browser (spec WEB §4). */
export function createWebPlatform(browser: BrowserWindow): OperationPlatform {
  const { location, localStorage, sessionStorage } = browser;
  return {
    kind: 'web',
    tokenStore: {
      // The refresh token is a cookie the page cannot read; nothing of a session is ever stored by the page.
      loadRefreshToken: () => Promise.resolve(undefined),
      saveRefreshToken: () => Promise.resolve(),
      csrfToken: () => cookieOf(browser.document, '__Host-wp_csrf'),
      exclusive: (run) => whileNoOtherTab(browser.navigator.locks, run),
    },
    serverProfile: () => ({ baseUrl: location.origin }),
    playSound: createWebAudioSounds(),
    externalSignIn: {
      start: (providerId, from) => {
        sessionStorage.setItem(fromKey, from ?? '');
        const query = new URLSearchParams({
          clientKind: 'web',
          clientInstanceId: clientInstanceId(localStorage),
          redirect: `${basename}/auth/callback`,
        });
        location.assign(`/api/v1/auth/oidc/${encodeURIComponent(providerId)}/start?${query}`);
      },
      from: () => sessionStorage.getItem(fromKey) || undefined,
    },
    linkTo: (route) => `${location.origin}${basename}${route}`,
    storage: {
      get: (key) => localStorage.getItem(key),
      set: (key, value) => {
        localStorage.setItem(key, value);
      },
    },
  };
}
