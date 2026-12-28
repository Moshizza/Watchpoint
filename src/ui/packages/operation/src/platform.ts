import type { PlatformTokenStore } from '@watchpoint/api-client';

export type NotificationAnswer = 'default' | 'granted' | 'denied' | 'unsupported';

export interface SoundHandle {
  stop(): void;
}

/** A message channel between the windows of one client instance (`BroadcastChannel`-like; UIO §9 sound leader). */
export interface WindowChannel {
  postMessage(message: unknown): void;
  addEventListener(type: 'message', listener: (event: { data: unknown }) => void): void;
  removeEventListener(type: 'message', listener: (event: { data: unknown }) => void): void;
  close?(): void;
}

/** Which window of the client instance plays the alarm sounds, decided by the host (UIO §9). */
export interface SoundLeadership {
  isLeader(): boolean;
  /** Called when leadership may have changed; returns the unsubscribe function. */
  subscribe(listener: () => void): () => void;
}

/** What the hosting app (desktop or web) provides to the operation screens (spec UIO §3.1). */
export interface OperationPlatform {
  kind: 'desktop' | 'web';
  tokenStore: PlatformTokenStore;
  serverProfile(): { baseUrl: string; siteName?: string };
  /** Desktop only. */
  openInNewWindow?(route: string, options?: { monitor?: number }): void;
  /** Desktop only. */
  bringToFront?(): void;
  showOsNotification?(title: string, body: string, route?: string): void;
  /** Web only: the browser asks the person before it shows notifications. Omitted: they are always shown. */
  notifications?: {
    /** `unsupported`: this browser has none. */
    permission(): NotificationAnswer;
    /** Shows the browser's question; only after a click on the button for it. */
    ask(): Promise<NotificationAnswer>;
  };
  playSound(soundId: string, loop: boolean): SoundHandle;
  /**
   * The channel the windows use to elect the one that plays alarm sounds (desktop: IPC). Omitted: a
   * `BroadcastChannel` where the runtime has one, otherwise every window leads on its own.
   */
  windowChannel?(name: string): WindowChannel;
  /**
   * Desktop: the shell's main process elects the leader (most recently focused visible window, DSK §9);
   * when present it replaces the `windowChannel` election.
   */
  soundLeadership?: SoundLeadership;
  /** Web only: sign-in with an external provider (spec IDN §9). It leaves the page and comes back to `/auth/callback`. */
  externalSignIn?: {
    /** `from`: the route to open after it. */
    start(providerId: string, from: string | undefined): void;
    /** The route `start` was given. */
    from(): string | undefined;
  };
  /** The address of a route, to copy. Omitted: the page's address with the route as its fragment. */
  linkTo?(route: string): string;
  /** Per-user UI preferences. */
  storage: { get(key: string): string | null; set(key: string, value: string): void };
}
