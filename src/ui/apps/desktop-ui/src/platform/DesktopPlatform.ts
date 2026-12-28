import {
  createWebAudioSounds,
  type IdleStore,
  type OperationPlatform,
  type SoundHandle,
  type SoundLeadership,
} from '@watchpoint/operation';
import { sessionTokenKey, type WatchpointDesktopBridge } from '@watchpoint/desktop/bridge';

/** Per-user UI preferences live in the page's local storage (same origin as the node, per profile window). */
export interface PreferenceStorage {
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
}

/**
 * The operation UI's platform adapter inside the desktop shell (spec DSK §3, §9): tokens go to the shell's
 * vault through the preload bridge; the page is served by the node, so the API base URL is its origin.
 * Windows, bring to front, OS notifications and the sound leader are the shell's (main process).
 */
export function createDesktopPlatform(options: {
  bridge: WatchpointDesktopBridge;
  origin: string;
  storage: PreferenceStorage;
  siteName?: string;
  kiosk?: boolean | undefined;
  playSound?: (soundId: string, loop: boolean) => SoundHandle;
}): OperationPlatform {
  const { bridge, origin, storage } = options;
  const fail = (what: string) => (error: unknown) => {
    console.warn(`desktop: ${what} failed`, error);
  };
  return {
    kind: 'desktop',
    kiosk: options.kiosk === true,
    tokenStore: {
      loadRefreshToken: () => bridge.tokens.load(sessionTokenKey),
      saveRefreshToken: (token) => bridge.tokens.save(sessionTokenKey, token),
    },
    serverProfile: () => ({
      baseUrl: origin,
      ...(options.siteName === undefined ? {} : { siteName: options.siteName }),
    }),
    openInNewWindow: (route, windowOptions) => {
      bridge.windows
        .open(route, {
          kind: 'panel',
          ...(windowOptions?.monitor === undefined ? {} : { monitor: windowOptions.monitor }),
        })
        .catch(fail('open window'));
    },
    bringToFront: () => {
      bridge.windows.bringToFront().catch(fail('bring to front'));
    },
    showOsNotification: (title, body, route) => {
      bridge.notify(title, body, route).catch(fail('notification'));
    },
    playSound: options.playSound ?? createWebAudioSounds(),
    soundLeadership: shellSoundLeadership(bridge),
    // An older shell does not keep it: then the storage of the page, which its windows share.
    ...(bridge.idle === undefined ? {} : { idle: shellIdleStore(bridge.idle) }),
    storage: {
      get: (key) => storage.getItem(key),
      set: (key, value) => {
        storage.setItem(key, value);
      },
    },
  };
}

/** The idle lock that the shell keeps for all windows (DSK §9). */
export function shellIdleStore(idle: NonNullable<WatchpointDesktopBridge['idle']>): IdleStore {
  return {
    load: (userKey) => idle.load(userKey),
    input: (userKey, at) => {
      idle.input(userKey, at).catch(() => undefined);
    },
    lock: (userKey, last) => idle.lock(userKey, last),
    open: (userKey, at) => idle.open(userKey, at),
    subscribe: (userKey, listener) =>
      idle.onChange((changed, state) => {
        if (changed === userKey) {
          listener(state);
        }
      }),
    onPower: (listener) => idle.onPower(listener),
  };
}

/** The bridge exposed by the shell's preload script, when running inside the shell. */
export function desktopBridge(target: object = globalThis): WatchpointDesktopBridge | undefined {
  return (target as { watchpointDesktop?: WatchpointDesktopBridge }).watchpointDesktop;
}

/** The main process's sound leader (DSK §9): asked once, then kept up to date by its events. */
export function shellSoundLeadership(bridge: WatchpointDesktopBridge): SoundLeadership {
  let leader = false;
  const listeners = new Set<() => void>();
  const set = (value: boolean) => {
    if (value !== leader) {
      leader = value;
      for (const listener of listeners) {
        listener();
      }
    }
  };
  bridge.sound.onLeaderChange(set);
  void bridge.sound
    .isLeader()
    .then(set)
    .catch(() => undefined);
  return {
    isLeader: () => leader,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
  };
}
