import type { ApiClient, AuthProvider } from '@watchpoint/api-client';
import type { LiveClient } from '@watchpoint/live';
import { createContext, useContext } from 'react';
import type { LiveStatusFeed } from '../shared/liveStatus.ts';
import type { SessionEvents } from '../shared/session.ts';
import type { OperationExtension } from './extensions.ts';
import type { OperationPlatform } from '../platform.ts';

export interface OperationServices {
  platform: OperationPlatform;
  api: ApiClient;
  auth: AuthProvider;
  live: Pick<LiveClient, 'subscribe' | 'status' | 'serverTimeOffsetMs' | 'onRightsChanged'>;
  extensions: readonly OperationExtension[];
  /** Live connection status; the host passes `liveStatus.set` as the live client's `onStatus`. */
  liveStatus: LiveStatusFeed;
  /** Terminal live-stream reasons (`sessionRevoked`, `networkNotAllowed`, `maintenance` …) forwarded by the app's live client. */
  sessionEvents?: SessionEvents;
  /** Inactivity after which the UI locks and asks for the password again (SessionPolicy.IdleLock); no lock when absent. */
  idleLockMs?: number;
  /** `panel`: a secondary window (undocked panel) shows its route without the shell's chrome. Default `full`. */
  layout?: 'full' | 'panel';
  /** Navigation requests from the host (desktop: a notification was clicked), opened in the active tab. */
  navigation?: NavigationRequests;
}

/** A source of navigation requests (`/alarms/a1`). */
export interface NavigationRequests {
  /** Returns the unsubscribe function. */
  subscribe(listener: (route: string) => void): () => void;
}

export const OperationContext = createContext<OperationServices | undefined>(undefined);

export function useOperation(): OperationServices {
  const services = useContext(OperationContext);
  if (services === undefined) {
    throw new Error('OperationApp is missing');
  }
  return services;
}
