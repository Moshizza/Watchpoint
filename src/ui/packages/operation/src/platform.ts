import type { PlatformTokenStore } from '@watchpoint/api-client';

export interface SoundHandle {
  stop(): void;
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
  playSound(soundId: string, loop: boolean): SoundHandle;
  /** Per-user UI preferences. */
  storage: { get(key: string): string | null; set(key: string, value: string): void };
}
