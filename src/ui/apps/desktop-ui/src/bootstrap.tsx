import { createApiClient, createAuthProvider, type AuthProvider } from '@watchpoint/api-client';
import type { WatchpointDesktopBridge } from '@watchpoint/desktop/bridge';
import { initI18n } from '@watchpoint/i18n';
import { createLiveClient } from '@watchpoint/live';
import { OperationApp, createLiveStatusFeed, createSessionEvents } from '@watchpoint/operation';
import { applyTheme } from '@watchpoint/ui';
import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { watchNodeLoss } from './nodeLoss.ts';
import { createDesktopPlatform, type PreferenceStorage } from './platform/DesktopPlatform.ts';

/** en, fr or ar from the OS language (the node's supported cultures may narrow it later). */
export function cultureOf(language: string): 'en' | 'fr' | 'ar' {
  const lower = language.toLowerCase();
  return lower.startsWith('fr') ? 'fr' : lower.startsWith('ar') ? 'ar' : 'en';
}

/**
 * Starts the operation UI inside the shell (spec DSK §3, §4.2 step 5): the page is served by the node,
 * so the API and hub are same-origin; the refresh token lives in the shell's vault; the session resumes
 * from it; losing the node for 30 s asks the shell to fail over.
 */
export async function startDesktopUi(env: {
  bridge: WatchpointDesktopBridge;
  origin: string;
  storage: PreferenceStorage;
  language: string;
  root: HTMLElement;
}): Promise<void> {
  const { bridge, origin } = env;
  const info = await bridge.getInfo();
  const culture = cultureOf(env.language);
  const platform = createDesktopPlatform({ bridge, origin, storage: env.storage });
  const holder: { auth?: AuthProvider } = {};
  const api = createApiClient({
    baseUrl: origin,
    auth: {
      getAccessToken: () => holder.auth?.getAccessToken() ?? Promise.resolve(undefined),
      refresh: () => holder.auth?.refresh() ?? Promise.resolve(false),
    } as AuthProvider,
    language: () => culture,
  });
  const auth = createAuthProvider(api, platform.tokenStore, {
    kind: 'desktop',
    clientInstanceId: info.clientInstanceId,
    appVersion: info.shellVersion,
    ...(info.workstationId === undefined ? {} : { workstationId: info.workstationId }),
  });
  holder.auth = auth;

  const liveStatus = createLiveStatusFeed('disconnected');
  const sessionEvents = createSessionEvents();
  const live = createLiveClient({
    url: `${origin}/hub/v1?v=1`,
    auth,
    onStatus: (status) => liveStatus.set(status),
    onClosing: (reason) => sessionEvents.emit(reason),
  });
  auth.subscribe((session) => void (session === undefined ? live.stop() : live.start()));
  watchNodeLoss({
    feed: liveStatus,
    restAlive: async () => (await api.GET('/api/v1/system/info')).response.ok,
    failover: () => bridge.failover(),
  });

  await initI18n({
    culture,
    fetchTypesBundle: async (c) =>
      (await api.GET('/api/v1/i18n/types/{culture}', { params: { path: { culture: c } } })).data ?? {},
  });
  applyTheme('dark');
  // Resume the session from the stored refresh token; without one the sign-in page shows.
  await auth.refresh().catch(() => false);

  // Memory history: the page URL stays /app/desktop/?profile=… (the shell owns navigation, DSK §6).
  createRoot(env.root).render(
    <StrictMode>
      <OperationApp
        platform={platform}
        api={api}
        auth={auth}
        live={live}
        liveStatus={liveStatus}
        sessionEvents={sessionEvents}
        initialEntries={['/explore']}
      />
    </StrictMode>,
  );
}
