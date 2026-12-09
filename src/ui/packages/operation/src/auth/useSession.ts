import type { SessionInfo } from '@watchpoint/api-client';
import { useSyncExternalStore } from 'react';
import { useOperation } from '../app/context.tsx';

/** The current session, re-rendering on sign-in and sign-out. */
export function useSession(): SessionInfo | undefined {
  const { auth } = useOperation();
  return useSyncExternalStore(
    (listener) => auth.subscribe(listener),
    () => auth.session,
  );
}
