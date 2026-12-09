/**
 * The preload bridge contract, `window.watchpointDesktop` (spec DSK §7). Shared by the preload script,
 * the main-process handlers and the desktop UI bundle; part 1 methods only.
 */
export interface DesktopInfo {
  shellVersion: string;
  platform: 'win32' | 'linux' | 'darwin';
  profileId: string;
  clientInstanceId: string;
  workstationId?: string;
  /** False when the OS offers no secure storage: tokens live only until the shell quits (spec DSK §7). */
  tokensPersistent: boolean;
}

export interface WatchpointDesktopBridge {
  getInfo(): Promise<DesktopInfo>;
  tokens: {
    load(userKey: string): Promise<string | undefined>;
    save(userKey: string, token: string | undefined): Promise<void>;
  };
  /** Try the next node URL of the profile and reload the UI there (spec DSK §4.2 step 5). */
  failover(): Promise<void>;
  /** Opens an http(s) URL in the system browser after the user confirmed. */
  openExternal(url: string): Promise<void>;
}

/** IPC channel names (main ↔ preload). */
export const channels = {
  getInfo: 'wp:getInfo',
  tokensLoad: 'wp:tokens.load',
  tokensSave: 'wp:tokens.save',
  failover: 'wp:failover',
  openExternal: 'wp:openExternal',
  // Local pages only (app://local).
  profilesList: 'wp:profiles.list',
  profilesProbe: 'wp:profiles.probe',
  profilesConnect: 'wp:profiles.connect',
  profilesRemove: 'wp:profiles.remove',
  trustModel: 'wp:trust.model',
  trustAccept: 'wp:trust.accept',
  trustReject: 'wp:trust.reject',
  offlineRetry: 'wp:offline.retry',
  offlineState: 'wp:offline.state',
  about: 'wp:about',
} as const;

export type Channel = (typeof channels)[keyof typeof channels];

/** Key of the refresh token used by the operation UI's auth provider (one session per profile). */
export const sessionTokenKey = 'session';
