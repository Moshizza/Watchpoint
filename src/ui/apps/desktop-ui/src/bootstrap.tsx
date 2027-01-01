import { createApiClient, createAuthProvider, type AuthProvider } from '@watchpoint/api-client';
import { configurationExtension } from '@watchpoint/configuration';
import type { WatchpointDesktopBridge } from '@watchpoint/desktop/bridge';
import { initI18n, textsLimitMs } from '@watchpoint/i18n';
import { createSessionLive } from '@watchpoint/live';
import {
  Connecting,
  OperationApp,
  alarmsExtension,
  automationsExtension,
  connectingAfterMs,
  createLiveStatusFeed,
  createSessionEvents,
  journalsExtension,
  synopticsExtension,
  reportsExtension,
  videoExtension,
  rememberedColours,
  rememberedSkin,
} from '@watchpoint/operation';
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

/** The route a window opens on: the URL fragment of a secondary window (`#/alarms`), `/explore` otherwise. */
export function initialRoute(hash: string): string {
  const route = hash.startsWith('#') ? hash.slice(1) : hash;
  return /^\/(?:[^/\s#\\][^\s#\\]{0,510})?$/.test(route) ? route : '/explore';
}

/**
 * The operation UI's extensions in the desktop shell (alarms: UIO §7–§9; journals: UIO §10–§11; reports: RPT §8.4; video: VID §8; automations: AUT §10) and the
 * configuration side, which only the desktop app bundles (UIF §1, §4).
 */
export const desktopExtensions = [
  alarmsExtension,
  journalsExtension,
  reportsExtension,
  synopticsExtension,
  automationsExtension,
  videoExtension,
  configurationExtension,
];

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
  /** `location.hash`: the route of a secondary window. */
  hash?: string;
}): Promise<void> {
  const { bridge, origin } = env;
  const info = await bridge.getInfo();
  const culture = cultureOf(env.language);
  const platform = createDesktopPlatform({ bridge, origin, storage: env.storage, kiosk: info.kiosk });
  const holder: { auth?: AuthProvider } = {};
  const api = createApiClient({
    baseUrl: origin,
    auth: {
      getAccessToken: () => holder.auth?.getAccessToken() ?? Promise.resolve(undefined),
      refresh: () => holder.auth?.refresh() ?? Promise.resolve(false),
    } as AuthProvider,
    language: () => culture,
  });
  // An enrolled workstation signs in with its certificate through the shell (DSK §11.1).
  const auth = createAuthProvider(
    api,
    platform.tokenStore,
    {
      kind: 'desktop',
      clientInstanceId: info.clientInstanceId,
      appVersion: info.shellVersion,
      ...(info.workstationId === undefined ? {} : { workstationId: info.workstationId }),
      ...(info.workstationName === undefined ? {} : { workstationName: info.workstationName }),
    },
    info.workstationId === undefined ? {} : { signInWithCertificate: (body) => bridge.workstation.signIn(body) },
  );
  holder.auth = auth;

  const liveStatus = createLiveStatusFeed('disconnected');
  const sessionEvents = createSessionEvents();
  const { live } = createSessionLive({
    url: `${origin}/hub/v1?v=1`,
    auth,
    onStatus: (status) => liveStatus.set(status),
    onClosing: (reason) => sessionEvents.emit(reason),
  });
  // DSK §9: once signed in, the main window brings back the user's other windows and their places.
  const kind = bridge.windows.kind();
  let restoredFor: string | undefined;
  auth.subscribe((session) => {
    const user = session?.user?.id;
    if (kind === 'main' && user !== undefined && user !== restoredFor) {
      restoredFor = user;
      bridge.windows.restore(user).catch(() => undefined);
    }
  });
  watchNodeLoss({
    feed: liveStatus,
    restAlive: async () => (await api.GET('/api/v1/system/info')).response.ok,
    failover: () => bridge.failover(),
  });

  applyTheme('dark', document.documentElement, rememberedSkin(platform.storage), rememberedColours(platform.storage));
  const page = createRoot(env.root);
  // The texts of the app itself are here at once; what follows asks the node, and the page says so (UIO §4.2).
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
  // Resume the session from the stored refresh token; without one the sign-in page shows.
  await auth.refresh().catch(() => false);

  // Memory history: the page URL stays /app/desktop/?profile=… (the shell owns navigation, DSK §6).
  clearTimeout(waiting);
  page.render(
    <StrictMode>
      <OperationApp
        platform={platform}
        api={api}
        auth={auth}
        live={live}
        liveStatus={liveStatus}
        sessionEvents={sessionEvents}
        extensions={desktopExtensions}
        layout={kind === 'main' ? 'full' : 'panel'}
        navigation={{ subscribe: (listener) => bridge.onNavigate(listener) }}
        initialEntries={[initialRoute(env.hash ?? '')]}
      />
    </StrictMode>,
  );
}
