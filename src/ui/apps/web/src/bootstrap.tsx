import { createApiWithAuth, type AuthProvider } from '@watchpoint/api-client';
import { initI18n, textsLimitMs } from '@watchpoint/i18n';
import { createSessionLive } from '@watchpoint/live';
import {
  Connecting,
  OperationApp,
  connectingAfterMs,
  createLiveStatusFeed,
  createSessionEvents,
  rememberedColours,
  rememberedSkin,
} from '@watchpoint/operation';
import { applyTheme } from '@watchpoint/ui';
import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { webExtensions } from './extensions.ts';
import { askWhileDown } from './askWhileDown.ts';
import { pauseWhileHidden } from './pauseWhileHidden.ts';
import { createNotifications } from './platform/notifications.ts';
import { basename, clientInstanceId, createWebPlatform } from './platform/WebPlatform.ts';

/** en, fr or ar: the language chosen in this browser, else the browser's own. */
export function cultureOf(chosen: string | null, browser: string): 'en' | 'fr' | 'ar' {
  const language = (chosen ?? browser).toLowerCase();
  return language.startsWith('fr') ? 'fr' : language.startsWith('ar') ? 'ar' : 'en';
}

/**
 * The tabs of a browser share one session cookie. When another person signed in in another tab, this one gets that person's
 * session with its next refresh: it must not go on showing what the first one was allowed to see.
 */
export function reloadForAnotherUser(auth: Pick<AuthProvider, 'subscribe'>, reload: () => void): void {
  let shown: string | undefined;
  auth.subscribe((session) => {
    const user = session?.user?.id;
    if (shown !== undefined && user !== undefined && user !== shown) {
      reload();
    }
    // After a sign-out the page is empty: anybody may sign in on it.
    shown = user;
  });
}

/** Starts the web client (spec WEB §3): API and hub on the page's origin, the session goes on from its cookie. */
export async function startWebClient(root: HTMLElement, browser: Window & typeof globalThis): Promise<void> {
  const { origin } = browser.location;
  const notifications = createNotifications(browser);
  const platform = { ...createWebPlatform(browser), ...notifications.platform };
  const culture = cultureOf(platform.storage.get('wp.language'), browser.navigator.language);
  const sessionEvents = createSessionEvents();
  const refusedNetwork = () => {
    stream.end();
    sessionEvents.emit('networkNotAllowed');
  };
  const { api, auth } = createApiWithAuth({
    baseUrl: origin,
    language: () => culture,
    store: platform.tokenStore,
    client: {
      kind: 'web',
      get clientInstanceId() {
        return clientInstanceId(browser.localStorage);
      },
      appVersion: 'web',
    },
    onForbidden: (error) => {
      if (error.code === 'identity.web.network_not_allowed') {
        refusedNetwork();
      }
    },
  });

  const liveStatus = createLiveStatusFeed('disconnected');
  const stream = createSessionLive({
    url: `${origin}/hub/v1?v=1`,
    auth,
    onStatus: (status) => liveStatus.set(status),
    onClosing: (reason) => sessionEvents.emit(reason),
    onTooMany: () => liveStatus.tooMany(),
    onSlow: () => liveStatus.slow(),
  });
  pauseWhileHidden(browser.document, stream.live);
  auth.subscribe((session) => {
    if (session === undefined) {
      notifications.closeAll();
    }
  });
  askWhileDown(liveStatus, () => (stream.running() ? api.request('GET', '/api/v1/auth/me', {}) : Promise.resolve()));
  reloadForAnotherUser(auth, () => browser.location.reload());

  applyTheme('dark', document.documentElement, rememberedSkin(platform.storage), rememberedColours(platform.storage));
  const page = createRoot(root);
  // The texts of the app itself are here at once. What follows asks the node, and waits for the other tabs of the browser
  // (spec WEB §4): the page says so.
  await initI18n({ culture });
  const waiting = setTimeout(() => page.render(<Connecting />), connectingAfterMs);
  await initI18n({
    culture,
    // A refused or failed request must throw: an empty bundle would be kept for good.
    fetchTypesBundle: async (c) => {
      const { data } = await api.GET('/api/v1/i18n/types/{culture}', {
        params: { path: { culture: c } },
        signal: AbortSignal.timeout(textsLimitMs),
      });
      if (data === undefined) {
        throw new Error(`No types bundle for ${c}`);
      }
      return data;
    },
  });
  // Reading the texts of the packages went on with the session, if there is one: to renew it again would only keep the other tabs waiting.
  if (auth.session === undefined) {
    await auth.refresh().catch(() => false);
  }

  clearTimeout(waiting);
  page.render(
    <StrictMode>
      <OperationApp
        platform={platform}
        api={api}
        auth={auth}
        live={stream.live}
        liveStatus={liveStatus}
        sessionEvents={sessionEvents}
        extensions={webExtensions}
        navigation={notifications.navigation}
        basename={basename}
      />
    </StrictMode>,
  );
}
