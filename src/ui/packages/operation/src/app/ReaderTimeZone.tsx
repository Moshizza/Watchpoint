import { useApiQuery } from '@watchpoint/api-client/react';
import { setReaderTimeZone } from '@watchpoint/i18n';
import { useEffect, useSyncExternalStore } from 'react';
import { useOperation } from './context.tsx';

/**
 * Gives the texts the time zone of who reads them (UIC §8.2): the one of the person's profile, else the site's. Until it is
 * known, and on the sign-in page, it is the browser's.
 */
export function ReaderTimeZone() {
  const { auth } = useOperation();
  const subscribe = (listener: () => void) => auth.subscribe(listener);
  const signedIn = useSyncExternalStore(subscribe, () => auth.session?.user !== undefined);
  const profile = useSyncExternalStore(subscribe, () => auth.session?.user?.['timeZone']);
  const own = typeof profile === 'string' && profile !== '' ? profile : undefined;
  const site = useApiQuery<{ defaultTimezone?: string }>('/api/v1/site', undefined, {
    staleTime: 300_000,
    enabled: signedIn && own === undefined,
  });
  const zone = signedIn ? (own ?? site.data?.defaultTimezone) : undefined;
  useEffect(() => setReaderTimeZone(zone), [zone]);
  return null;
}
