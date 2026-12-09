import type { ApiClient, AuthProvider } from '@watchpoint/api-client';
import type { LiveClient } from '@watchpoint/live';
import { createContext, useContext } from 'react';
import type { OperationExtension } from './extensions.ts';
import type { OperationPlatform } from '../platform.ts';

export interface OperationServices {
  platform: OperationPlatform;
  api: ApiClient;
  auth: AuthProvider;
  live: Pick<LiveClient, 'subscribe' | 'status' | 'serverTimeOffsetMs'>;
  extensions: readonly OperationExtension[];
}

export const OperationContext = createContext<OperationServices | undefined>(undefined);

export function useOperation(): OperationServices {
  const services = useContext(OperationContext);
  if (services === undefined) {
    throw new Error('OperationApp is missing');
  }
  return services;
}
