import type { OperationPlatform, SoundHandle } from '@watchpoint/operation';
import { sessionTokenKey, type WatchpointDesktopBridge } from '@watchpoint/desktop/bridge';

/** Per-user UI preferences live in the page's local storage (same origin as the node, per profile window). */
export interface PreferenceStorage {
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
}

/**
 * The operation UI's platform adapter inside the desktop shell (spec DSK §3): tokens go to the shell's
 * vault through the preload bridge; the page is served by the node, so the API base URL is its origin.
 */
export function createDesktopPlatform(options: {
  bridge: WatchpointDesktopBridge;
  origin: string;
  storage: PreferenceStorage;
  siteName?: string;
  playSound?: (soundId: string, loop: boolean) => SoundHandle;
}): OperationPlatform {
  const { bridge, origin, storage } = options;
  return {
    kind: 'desktop',
    tokenStore: {
      loadRefreshToken: () => bridge.tokens.load(sessionTokenKey),
      saveRefreshToken: (token) => bridge.tokens.save(sessionTokenKey, token),
    },
    serverProfile: () => ({
      baseUrl: origin,
      ...(options.siteName === undefined ? {} : { siteName: options.siteName }),
    }),
    playSound: options.playSound ?? (() => ({ stop: () => undefined })),
    storage: {
      get: (key) => storage.getItem(key),
      set: (key, value) => {
        storage.setItem(key, value);
      },
    },
  };
}

/** The bridge exposed by the shell's preload script, when running inside the shell. */
export function desktopBridge(target: object = globalThis): WatchpointDesktopBridge | undefined {
  return (target as { watchpointDesktop?: WatchpointDesktopBridge }).watchpointDesktop;
}
