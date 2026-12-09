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
  live: Pick<LiveClient, 'subscribe' | 'status' | 'serverTimeOffsetMs'>;
  extensions: readonly OperationExtension[];
  /** Live connection status; the host passes `liveStatus.set` as the live client's `onStatus`. */
  liveStatus: LiveStatusFeed;
  /** Terminal live-stream reasons (`sessionRevoked`, `maintenance`) forwarded by the app's live client. */
  sessionEvents?: SessionEvents;
  /** Inactivity after which the UI locks and asks for the password again (SessionPolicy.IdleLock); no lock when absent. */
  idleLockMs?: number;
}

export const OperationContext = createContext<OperationServices | undefined>(undefined);

export function useOperation(): OperationServices {
  const services = useContext(OperationContext);
  if (services === undefined) {
    throw new Error('OperationApp is missing');
  }
  return services;
}
