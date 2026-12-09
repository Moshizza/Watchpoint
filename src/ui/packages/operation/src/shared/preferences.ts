import { useCallback, useMemo } from 'react';
import { useOperation } from '../app/context.tsx';
import { useSession } from '../auth/useSession.ts';

/** Per-user UI preferences kept in the platform storage (spec UIO §4.2: panel sizes, last route, favourites). */
export function usePreferences() {
  const { platform } = useOperation();
  const userId = useSession()?.user?.id ?? 'anonymous';
  const key = useCallback((name: string) => `wp.${userId}.${name}`, [userId]);
  const read = useCallback(
    <T>(name: string, fallback: T): T => {
      const raw = platform.storage.get(key(name));
      if (raw === null) {
        return fallback;
      }
      try {
        return JSON.parse(raw) as T;
      } catch {
        return fallback;
      }
    },
    [platform, key],
  );
  const write = useCallback(
    (name: string, value: unknown) => {
      platform.storage.set(key(name), JSON.stringify(value));
    },
    [platform, key],
  );
  return useMemo(() => ({ read, write }), [read, write]);
}
