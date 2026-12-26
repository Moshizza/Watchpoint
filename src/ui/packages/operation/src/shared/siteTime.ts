import { useApiQuery } from '@watchpoint/api-client/react';
import { formatDateTime, useCulture } from '@watchpoint/i18n';
import { useCallback, useEffect, useState } from 'react';

/** The time zone of the site (`GET /site`): every time of the operation side is in it (UIO §7); the browser's until known. */
export function useSiteTimeZone(): string {
  const site = useApiQuery<{ defaultTimezone?: string }>('/api/v1/site', undefined, { staleTime: 300_000 });
  return site.data?.defaultTimezone ?? Intl.DateTimeFormat().resolvedOptions().timeZone;
}

/** Formats a time in the site's time zone and the user's culture; nothing for a time that is not known. */
export function useSiteTime(): (iso: string | null | undefined) => string {
  const timeZone = useSiteTimeZone();
  const { culture } = useCulture();
  return useCallback(
    (iso) => (iso == null || iso === '' ? '' : formatDateTime(iso, { culture, timeZone, style: 'short' })),
    [culture, timeZone],
  );
}

/** The current time, taken again every `everyMs`: "2 minutes ago" goes on being true. */
export function useNow(everyMs: number): number {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), everyMs);
    return () => clearInterval(timer);
  }, [everyMs]);
  return now;
}
